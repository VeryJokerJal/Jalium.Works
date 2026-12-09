using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>The original cut offsets and the end of the new text in the final replacement paragraph.</summary>
public sealed record TextParagraphSpanSelection(int Start, int End, int ReplacementEnd);

/// <summary>Replaces one contiguous span of paragraphs in the body or in a single table cell.</summary>
public sealed record ReplaceTextParagraphSpan(Guid FirstParagraphId, Guid LastParagraphId,
    ImmutableArray<TextParagraph> Paragraphs, Guid? TableId, Guid? CellId, string Author, DateTimeOffset At) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextParagraphSpanSelection? Selection { get; init; }

    public ImmutableDictionary<Guid, Guid?> TableAnchors { get; init; } = ImmutableDictionary<Guid, Guid?>.Empty;
    public override ImmutableArray<Guid> Targets => TableId is { } table ? [FirstParagraphId, table] : [FirstParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持段落替换。");
        if (text.TrackTextRevisions || text.EditingProtection is { IsActive: true })
            throw new InvalidOperationException("当前修订或编辑限制保护了段落边界。");
        if (Paragraphs.IsDefaultOrEmpty || Paragraphs[0]?.Id != FirstParagraphId || !TextRevisions.IsAuthor(Author) ||
            TableId.HasValue != CellId.HasValue || TableAnchors is null)
            throw new InvalidDataException("段落替换内容无效。");

        var tables = text.Tables;
        var body = text.Paragraphs;
        if (TableId is { } tableId)
        {
            int tableIndex = DocumentValidation.IndexOf(tables, item => item.Id == tableId);
            var table = tables[tableIndex];
            var slot = new TextTableGrid(table).Owners().FirstOrDefault(owner => owner.Cell.Id == CellId);
            if (slot.Cell is null) throw new EditConflictException("替换位置的单元格已移除。");
            var row = table.Rows[slot.Row];
            var cell = slot.Cell with { Paragraphs = Splice(slot.Cell.Paragraphs) };
            tables = tables.SetItem(tableIndex, table with
            {
                Rows = table.Rows.SetItem(slot.Row, row with { Cells = row.Cells.SetItem(slot.Index, cell) })
            });
        }
        else body = Splice(body);

        foreach (var (id, anchor) in TableAnchors)
        {
            int index = DocumentValidation.IndexOf(tables, item => item.Id == id);
            var table = tables[index];
            if (table.ParentCellId != CellId || table.AfterParagraphId != LastParagraphId ||
                !Paragraphs.Any(item => item.Id == anchor))
                throw new InvalidDataException("表格锚点与替换区域不一致。");
            tables = tables.SetItem(index, table with { AfterParagraphId = anchor });
        }
        var projection = TextNavigation.RemapBookmarks(text, text with { Paragraphs = body, Tables = tables }, spanningOnly: true);
        var updated = (TextDocument)new ReplaceParagraphs(projection.Paragraphs, projection.Tables, UseSuppliedPictures: true,
            UseSuppliedFields: true, UseSuppliedNavigation: true, RevisionAuthor: Author, RevisionTime: At).Apply(text);
        return Selection is { } selection && !ReferenceEquals(updated, text)
            ? TextComments.RemapReplacement(text, updated, new(FirstParagraphId, selection.Start),
                new(LastParagraphId, selection.End), new(Paragraphs[^1].Id, selection.ReplacementEnd))
            : updated;
    }

    private ImmutableArray<TextParagraph> Splice(ImmutableArray<TextParagraph> current)
    {
        int first = DocumentValidation.FindIndex(current, item => item.Id == FirstParagraphId);
        int last = DocumentValidation.FindIndex(current, item => item.Id == LastParagraphId);
        if (first < 0 || last < first) throw new EditConflictException("替换位置的段落已移除或重新排列。");
        return current.RemoveRange(first, last - first + 1).InsertRange(first, Paragraphs);
    }
}
