using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum TextLineSpacingRule { Multiple, AtLeast, Exact }
public enum TextTabAlignment { Left, Center, Right, Decimal, Bar, Clear, Number }
public enum TextTabLeader { None, Dot, Hyphen, Underline, Heavy, MiddleDot }

/// <summary>A multiple of the measured line height, or a minimum or exact height in points.</summary>
public sealed record TextLineSpacing(TextLineSpacingRule Rule, double Value);

/// <summary>A position in points from the column or cell edge. Clear removes an inherited stop at that position.</summary>
public sealed record TextTabStop(double Position, TextTabAlignment Alignment = TextTabAlignment.Left, TextTabLeader Leader = TextTabLeader.None)
{
    internal static TextTabStop Next(ImmutableArray<TextTabStop> stops, double position, double interval)
    {
        TextTabStop? next = null;
        foreach (var stop in stops)
            if (stop.Position > position + .025 && stop.Alignment is not (TextTabAlignment.Clear or TextTabAlignment.Bar or TextTabAlignment.Number) &&
                (next is null || stop.Position < next.Position))
                next = stop;
        return next ?? new((Math.Floor((position + .025) / interval) + 1) * interval);
    }

    internal double FieldOffset(double width, double? beforeDecimal) => Alignment switch
    {
        TextTabAlignment.Center => width / 2,
        TextTabAlignment.Right => width,
        TextTabAlignment.Decimal => beforeDecimal ?? width,
        _ => 0
    };

    internal static string DecimalSymbol(string? language)
    {
        if (language is null) return ".";
        try { return CultureInfo.GetCultureInfo(language).NumberFormat.NumberDecimalSeparator; }
        catch (CultureNotFoundException) { return "."; }
    }
}

/// <summary>Paragraph layout overrides in points. A negative first-line indent makes a hanging indent.</summary>
public sealed record TextParagraphLayout(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LeftIndent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? RightIndent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FirstLineIndent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SpaceBefore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SpaceAfter = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TextLineSpacing? LineSpacing = null)
{
    private readonly ImmutableArray<TextTabStop> _tabs = [];
    public ImmutableArray<TextTabStop> Tabs { get => _tabs; init => _tabs = value.IsDefault ? [] : value; }

    /// <summary>
    /// True starts the paragraph at the right edge, false at the left.
    /// Null inherits from the list or style and otherwise uses the text's natural direction.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RightToLeft { get; init; }

    public const double StandardTabWidth = 36;
    internal const int TabLimit = 64;
    internal static TextParagraphLayout Empty { get; } = new();

    internal double NumberTabAfter(double position, double? defaultTabWidth, bool ignoreHangingIndent)
    {
        double? nearest = !ignoreHangingIndent && FirstLineIndent < 0 && LeftIndent > position + .025 ? LeftIndent : null;
        foreach (var stop in Tabs)
            if (stop.Alignment == TextTabAlignment.Number && stop.Position > position + .025 &&
                (nearest is null || stop.Position < nearest))
                nearest = stop.Position;
        double interval = defaultTabWidth ?? StandardTabWidth;
        return nearest ?? (Math.Floor((position + .025) / interval) + 1) * interval;
    }

    internal TextParagraphLayout Overlay(TextParagraphLayout? parent)
    {
        if (parent is null) return this;
        var tabs = Tabs.IsEmpty ? parent.Tabs : parent.Tabs.IsEmpty ? Tabs :
            parent.Tabs.Concat(Tabs).GroupBy(stop => stop.Position).Select(group => group.Last())
                .OrderBy(stop => stop.Position).ToImmutableArray();
        return new(LeftIndent ?? parent.LeftIndent, RightIndent ?? parent.RightIndent, FirstLineIndent ?? parent.FirstLineIndent,
            SpaceBefore ?? parent.SpaceBefore, SpaceAfter ?? parent.SpaceAfter, LineSpacing ?? parent.LineSpacing)
        {
            Tabs = tabs, RightToLeft = RightToLeft ?? parent.RightToLeft
        };
    }

    internal static bool ValidIndent(double value) => double.IsFinite(value) && value is >= -1584 and <= 1584;
    internal static bool ValidSpace(double value) => double.IsFinite(value) && value is >= 0 and <= 1584;
    internal static bool ValidDefaultTab(double value) => double.IsFinite(value) && value is >= .05 and <= short.MaxValue / 20d;
    internal static bool ValidLeading(TextLineSpacing value) => Enum.IsDefined(value.Rule) && double.IsFinite(value.Value) &&
        value.Value >= (value.Rule == TextLineSpacingRule.Multiple ? 1d / 240 : .05) &&
        value.Value <= (value.Rule == TextLineSpacingRule.Multiple ? 100 : 1584);

    internal bool IsValid => IsValidWithIndent(ValidIndent);
    internal bool IsValidForNumberingLevel => IsValidWithIndent(TextNumbering.ValidLevelIndent);

    private bool IsValidWithIndent(Func<double, bool> validIndent) => (LeftIndent is not { } left || validIndent(left)) &&
        (RightIndent is not { } right || validIndent(right)) && (FirstLineIndent is not { } first || validIndent(first)) &&
        (SpaceBefore is not { } before || ValidSpace(before)) && (SpaceAfter is not { } after || ValidSpace(after)) &&
        (LineSpacing is not { } spacing || ValidLeading(spacing)) && Tabs.Length <= TabLimit &&
        Tabs.All(stop => stop is not null && (stop.Alignment == TextTabAlignment.Number ? validIndent(stop.Position) : ValidIndent(stop.Position)) &&
            Enum.IsDefined(stop.Alignment) &&
            Enum.IsDefined(stop.Leader) && (stop.Alignment != TextTabAlignment.Clear || stop.Leader == TextTabLeader.None)) &&
        Tabs.Select(stop => Math.Round(stop.Position * 20, MidpointRounding.AwayFromZero)).Distinct().Count() == Tabs.Length;
}

/// <summary>Updates direct formatting on a body or table paragraph. Null layout restores inherited geometry.</summary>
public sealed record SetTextParagraphLayout(Guid ParagraphId, TextParagraphLayout? Layout, ParagraphAlignment? Alignment = null,
    bool InheritAlignment = false) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RevisionAuthor { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RevisionTime { get; init; }

    public override ImmutableArray<Guid> Targets => [ParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持段落布局。");
        if (Layout?.IsValid == false || Alignment is { } alignment && !Enum.IsDefined(alignment))
            throw new InvalidDataException("段落的缩进、间距、对齐或制表位超出可用范围。");
        var paragraph = TextComments.Paragraphs(text).FirstOrDefault(item => item.Id == ParagraphId) ??
            throw new InvalidDataException("找不到要设置的段落。");
        var layout = Layout == TextParagraphLayout.Empty ? null : Layout;
        if (layout is not null && paragraph.Layout is { } previous && layout.Tabs.SequenceEqual(previous.Tabs))
            layout = layout with { Tabs = previous.Tabs };
        var updated = paragraph with
        {
            Layout = layout,
            Alignment = InheritAlignment ? ParagraphAlignment.Left : Alignment ?? paragraph.Alignment,
            ExplicitAlignment = !InheritAlignment && (Alignment is { } set ? set == ParagraphAlignment.Left : paragraph.ExplicitAlignment)
        };
        if (paragraph == updated) return text;
        int index = text.Paragraphs.IndexOf(paragraph);
        var result = index >= 0 ? text with { Paragraphs = text.Paragraphs.SetItem(index, updated) } : text with
        {
            Tables = text.Tables.Select(table => table with { Rows = table.Rows.Select(row => row with
            {
                Cells = row.Cells.Select(cell => cell.Paragraphs.Contains(paragraph) ? cell with
                    { Paragraphs = cell.Paragraphs.Replace(paragraph, updated) } : cell).ToImmutableArray()
            }).ToImmutableArray() }).ToImmutableArray()
        };
        return TextStructureRevisions.TrackFormat(text, result, paragraph, RevisionAuthor, RevisionTime);
    }
}

/// <summary>Sets the automatic tab interval in points. Null restores the document default.</summary>
public sealed record SetTextDefaultTabWidth(double? Width) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IgnoreHangingIndentForNumberingTab { get; init; }

    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持默认制表位。");
        if (Width is { } width && !TextParagraphLayout.ValidDefaultTab(width)) throw new InvalidDataException("默认制表位间距无效。");
        bool ignore = IgnoreHangingIndentForNumberingTab ?? text.IgnoreHangingIndentForNumberingTab;
        return Width == text.DefaultTabWidth && ignore == text.IgnoreHangingIndentForNumberingTab ? text :
            text with { DefaultTabWidth = Width, IgnoreHangingIndentForNumberingTab = ignore };
    }
}
