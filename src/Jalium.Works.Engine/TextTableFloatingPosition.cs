using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum TextTablePositionReference { Text, Margin, Page }
public enum TextTablePositionAlignment { Offset, Start, Center, End, Inside, Outside, Inline }

/// <summary>Position and text clearance for a floating body table, in points.</summary>
/// <param name="AnchorParagraphId">The body paragraph to which the table is attached. Null resolves from its logical block order.</param>
public sealed record TextTableFloatingPosition(
    Guid? AnchorParagraphId = null,
    TextTablePositionReference Horizontal = TextTablePositionReference.Text,
    TextTablePositionReference Vertical = TextTablePositionReference.Margin,
    double X = 0, double Y = 0,
    TextTablePositionAlignment HorizontalAlignment = TextTablePositionAlignment.Offset,
    TextTablePositionAlignment VerticalAlignment = TextTablePositionAlignment.Offset,
    double DistanceLeft = 0, double DistanceTop = 0, double DistanceRight = 0, double DistanceBottom = 0,
    bool AllowOverlap = true)
{
    internal bool IsValid => AnchorParagraphId != Guid.Empty &&
        Enum.IsDefined(Horizontal) && Enum.IsDefined(Vertical) &&
        Enum.IsDefined(HorizontalAlignment) && HorizontalAlignment != TextTablePositionAlignment.Inline &&
        Enum.IsDefined(VerticalAlignment) && ValidOffset(X, HorizontalAlignment) && ValidOffset(Y, VerticalAlignment) &&
        ValidDistance(DistanceLeft) && ValidDistance(DistanceTop) && ValidDistance(DistanceRight) && ValidDistance(DistanceBottom);

    private static bool ValidOffset(double value, TextTablePositionAlignment alignment) =>
        value is >= (int.MinValue / 20d) and <= (int.MaxValue / 20d) &&
        (alignment == TextTablePositionAlignment.Offset || value == 0);

    private static bool ValidDistance(double value) => value is >= 0 and <= (int.MaxValue / 20d);

    internal static ImmutableArray<TextTable> AlignAnchors(ImmutableArray<TextTable> tables, ImmutableArray<TextParagraph> paragraphs)
    {
        if (paragraphs.IsDefaultOrEmpty || tables.IsDefaultOrEmpty || !tables.Any(table => table?.FloatingPosition is not null)) return tables;
        var indices = new Dictionary<Guid, int>();
        for (int i = 0; i < paragraphs.Length; i++) indices.TryAdd(paragraphs[i].Id, i);
        ImmutableArray<TextTable>.Builder? updated = null;
        for (int i = 0; i < tables.Length; i++)
        {
            var table = tables[i];
            if (table is not { ParentCellId: null, FloatingPosition: { } position }) continue;
            int next;
            if (position.AnchorParagraphId is { } anchor && indices.TryGetValue(anchor, out int ordinal)) next = ordinal;
            else next = table.AfterParagraphId is { } previous && indices.TryGetValue(previous, out int index) ? index + 1 : 0;
            Guid? before = next < paragraphs.Length ? paragraphs[next].Id : null;
            Guid? after = next > 0 ? paragraphs[next - 1].Id : null;
            if (before != position.AnchorParagraphId || after != table.AfterParagraphId)
                (updated ??= tables.ToBuilder())[i] = table with
                {
                    AfterParagraphId = after,
                    FloatingPosition = position with { AnchorParagraphId = before }
                };
        }
        return updated?.MoveToImmutable() ?? tables;
    }
}

/// <summary>Sets the native floating position for a body table. Passing null returns the table to the text flow.</summary>
public sealed record SetTextTableFloatingPosition(Guid TableId, TextTableFloatingPosition? Position) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Position?.AnchorParagraphId is { } anchor ? [TableId, anchor] : [TableId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持浮动表格。");
        int index = DocumentValidation.IndexOf(text.Tables, table => table.Id == TableId);
        var current = text.Tables[index];
        if (Position is not null && (current.ParentCellId is not null || !Position.IsValid ||
            Position.AnchorParagraphId is { } anchor && !text.Paragraphs.Any(paragraph => paragraph.Id == anchor)))
            throw new InvalidDataException("浮动位置需要有效的正文表格、锚点和坐标。");
        if (current.FloatingPosition == Position) return text;
        var tables = TextTableFloatingPosition.AlignAnchors(
            text.Tables.SetItem(index, current with { FloatingPosition = Position }), text.Paragraphs);
        return tables[index] == current ? text : text with { Tables = tables };
    }
}
