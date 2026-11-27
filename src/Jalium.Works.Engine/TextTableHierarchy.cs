using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed class TextTableHierarchy(ImmutableArray<TextTable> tables)
{
    internal const int MaximumDepth = 32;
    internal const int MaximumTables = 2_000;
    private readonly ILookup<Guid?, TextTable> _children = tables.ToLookup(table => table.ParentCellId);
    private readonly ILookup<(Guid? Cell, Guid? Paragraph), TextTable> _anchors = tables.ToLookup(table => (table.ParentCellId, table.AfterParagraphId));
    private Dictionary<Guid, TextTableOwner>? _owners;

    internal IEnumerable<TextTable> At(Guid? cell, Guid? after) => _anchors[(cell, after)];
    internal IEnumerable<TextTable> Children(Guid cell) => _children[cell];
    internal IEnumerable<TextTable> Roots => _children[null];

    internal TextTableOwner? ParentOf(TextTable table) => table.ParentCellId is { } parent &&
        (_owners ??= FindOwners()).TryGetValue(parent, out var owner) ? owner : null;

    internal IEnumerable<TextTable> Descendants(TextTable table)
    {
        foreach (var cell in table.Rows.SelectMany(row => row.Cells))
            foreach (var child in Children(cell.Id))
            {
                yield return child;
                foreach (var descendant in Descendants(child)) yield return descendant;
            }
    }

    internal IEnumerable<TextParagraph> BodyParagraphs(ImmutableArray<TextParagraph> paragraphs) => BlockParagraphs(null, paragraphs);
    internal IEnumerable<TextParagraph> CellParagraphs(TextTableCell cell) => BlockParagraphs(cell.Id, cell.Paragraphs);
    internal IEnumerable<TextParagraph> TableParagraphs(TextTable table) => table.Rows.SelectMany(row => row.Cells).SelectMany(CellParagraphs);

    internal IEnumerable<TextTable> TablesInCell(TextTableCell cell) => At(cell.Id, null)
        .Concat(cell.Paragraphs.SelectMany(paragraph => At(cell.Id, paragraph.Id)));

    internal int Depth(TextTable table)
    {
        int depth = 1;
        while (table.ParentCellId is not null)
        {
            if (++depth > MaximumDepth || ParentOf(table) is not { } owner)
                throw new InvalidDataException("嵌套表格的父级无效，或嵌套层数超出容量。");
            table = owner.Table;
        }
        return depth;
    }

    internal void Validate()
    {
        foreach (var table in tables)
        {
            if (table.ParentCellId is null) continue;
            if (ParentOf(table) is not { } parent || table.AfterParagraphId is { } paragraph &&
                !parent.Slot.Cell.Paragraphs.Any(item => item.Id == paragraph))
                throw new InvalidDataException("嵌套表格的锚点必须位于所属单元格内。");
            _ = Depth(table);
        }
    }

    private IEnumerable<TextParagraph> BlockParagraphs(Guid? cell, ImmutableArray<TextParagraph> paragraphs)
    {
        foreach (var child in At(cell, null).SelectMany(TableParagraphs)) yield return child;
        foreach (var paragraph in paragraphs)
        {
            yield return paragraph;
            foreach (var child in At(cell, paragraph.Id).SelectMany(TableParagraphs)) yield return child;
        }
    }

    private Dictionary<Guid, TextTableOwner> FindOwners()
    {
        var referenced = _children.Where(group => group.Key.HasValue).Select(group => group.Key!.Value).ToHashSet();
        var owners = new Dictionary<Guid, TextTableOwner>();
        foreach (var table in tables)
            foreach (var cell in new TextTableGrid(table).Owners())
                if (referenced.Contains(cell.Cell.Id)) owners.Add(cell.Cell.Id, new(table, cell));
        return owners;
    }
}

internal readonly record struct TextTableOwner(TextTable Table, TextTableSlot Slot);
