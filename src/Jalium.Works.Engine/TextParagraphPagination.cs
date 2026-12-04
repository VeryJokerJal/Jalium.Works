using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>Paragraph pagination overrides. Null values inherit the corresponding style property.</summary>
public sealed record TextParagraphPagination(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? WidowControl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? KeepWithNext = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? KeepTogether = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PageBreakBefore = null)
{
    /// <summary>The one-position inline page break marker within a text run.</summary>
    public const char PageBreak = '\v';

    internal static TextParagraphPagination Empty { get; } = new();

    internal TextParagraphPagination Overlay(TextParagraphPagination? inherited) => inherited is null ? this : new(
        WidowControl ?? inherited.WidowControl,
        KeepWithNext ?? inherited.KeepWithNext,
        KeepTogether ?? inherited.KeepTogether,
        PageBreakBefore ?? inherited.PageBreakBefore);

    internal static TextParagraphPagination ForTableRow(TextStyleResolver styles,
        TextTableStyleResolver.TableAppearance tableStyle, TextTableSlot firstCell)
    {
        if (!firstCell.IsOwner || firstCell.Cell.Paragraphs.IsEmpty) return Empty;
        var paragraph = firstCell.Cell.Paragraphs[0];
        var style = styles.ForParagraph(paragraph, tableStyle.Resolve(firstCell).Text);
        return TextStyleResolver.Pagination(paragraph, style);
    }
}

/// <summary>Sets or clears direct pagination overrides for a body paragraph.</summary>
public sealed record SetTextParagraphPagination(Guid ParagraphId, TextParagraphPagination? Pagination) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持段落分页设置。");
        int index = DocumentValidation.IndexOf(text.Paragraphs, paragraph => paragraph.Id == ParagraphId);
        var paragraph = text.Paragraphs[index];
        var pagination = Pagination == TextParagraphPagination.Empty ? null : Pagination;
        if (paragraph.Pagination == pagination) return text;
        return text with { Paragraphs = text.Paragraphs.SetItem(index, paragraph with { Pagination = pagination }) };
    }
}
