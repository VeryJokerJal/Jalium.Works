using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal sealed class WordReviewContent
{
    private readonly Dictionary<Guid, string> _locations = [];
    private readonly Dictionary<Guid, int> _tables = [];
    private readonly HashSet<Guid> _fieldParagraphs = [];
    private readonly Dictionary<Guid, Guid> _listIds;
    private readonly Dictionary<Guid, Guid> _styleIds;
    private readonly Dictionary<Guid, Guid> _nativeListIds;
    private readonly TextDocument _display;
    private readonly Dictionary<Guid, (Guid ParagraphId, int Offset)> _archivedPositions;

    internal WordReviewContent(TextDocument document, TextDocument? display = null)
    {
        Document = document;
        _display = display ?? document;
        _archivedPositions = display is not null && !ReferenceEquals(document, _display)
            ? TextParagraphBoundaries.ArchivedPositions(display).ToDictionary() : [];
        _listIds = ReviewIds(document.Lists.Select(item => item.Id), "list");
        _styleIds = ReviewIds(document.ListStyles.Select(item => item.Id), "listStyle");
        _nativeListIds = _listIds.ToDictionary(item => item.Value, item => item.Key);
        for (int index = 0; index < _display.Paragraphs.Length; index++)
            _locations.Add(_display.Paragraphs[index].Id, $"第 {index + 1} 段");
        if (!document.FieldSpans.IsEmpty)
        {
            var positions = document.Paragraphs.Select((paragraph, index) => (paragraph.Id, index)).ToDictionary(item => item.Id, item => item.index);
            foreach (var span in document.FieldSpans)
            {
                int until = positions[span.End.ParagraphId];
                for (int index = positions[span.Start.ParagraphId]; index < until; index++)
                    _fieldParagraphs.Add(document.Paragraphs[index].Id);
                if (span.End.Offset > 0) _fieldParagraphs.Add(span.End.ParagraphId);
            }
        }
        for (int index = 0; index < _display.Tables.Length; index++)
        {
            var table = _display.Tables[index];
            _tables.Add(table.Id, index);
            for (int row = 0; row < table.Rows.Length; row++)
            {
                int column = 1;
                foreach (var cell in table.Rows[row].Cells)
                {
                    for (int paragraph = 0; paragraph < cell.Paragraphs.Length; paragraph++)
                        _locations.Add(cell.Paragraphs[paragraph].Id, $"表 {index + 1} · 第 {row + 1} 行第 {column} 列 · 第 {paragraph + 1} 段");
                    column += cell.ColumnSpan;
                }
            }
        }
    }

    internal TextDocument Document { get; }
    internal string Location(Guid id) => _locations[_archivedPositions.TryGetValue(id, out var position) ? position.ParagraphId : id];
    internal bool HasSpanningField(Guid id) => _fieldParagraphs.Contains(id);

    internal WordReviewFragment Paragraph(TextParagraph paragraph, int? offset = null, int? length = null, string? summary = null) =>
        new(Location(paragraph.Id), summary ?? Excerpt(offset is { } at && length is { } count
            ? paragraph.Text.Substring(at, count) : paragraph.Text),
            DisplayPoint(paragraph.Id, offset ?? 0), length ?? 0);

    internal WordReviewFragment Table(TextTable table, string? summary = null)
    {
        var paragraph = table.Rows.SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs).FirstOrDefault();
        return new($"表 {_tables[table.Id] + 1}", summary ?? TableSize(table), paragraph is null ? null : DisplayPoint(paragraph.Id, 0));
    }

    internal WordReviewFragment DocumentLayout() => new("文档版式", $"{_display.Paragraphs.Length} 段 · {_display.Tables.Length} 张表",
        _display.Paragraphs.FirstOrDefault() is { } paragraph ? new(paragraph.Id, 0) : null);

    private TextRangePoint DisplayPoint(Guid id, int offset) => _archivedPositions.TryGetValue(id, out var position)
        ? new(position.ParagraphId, position.Offset + offset) : new(id, offset);

    internal static string Excerpt(string text)
    {
        const int max = 132;
        int end = Math.Min(text.Length, max);
        if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
        return end == 0 ? "空白" : text[..end].Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ') +
            (end < text.Length ? "…" : "");
    }

    internal static string TableSize(TextTable table) =>
        $"{table.Rows.Length} 行 × {table.ColumnWidths.Length} 列 · {table.VerticalMerges.Length} 处纵向合并";

    internal static string Format(ImmutableArray<TextRun> runs)
    {
        var format = runs.FirstOrDefault()?.Format;
        if (format is null) return "继承样式";
        var parts = new List<string>();
        if (format.Bold) parts.Add("粗体");
        if (format.Italic) parts.Add("斜体");
        if (format.Underline) parts.Add("下划线");
        if (format.Font is { } name) parts.Add(name);
        if (format.PointSize is { } size) parts.Add(FormattableString.Invariant($"{size:0.##} pt"));
        if (format.Color is { } color) parts.Add(color);
        if (format.Highlight is { } highlight) parts.Add($"突出显示 {highlight}");
        if (format.CharacterStyleId is { } style) parts.Add(style);
        return parts.Count == 0 ? "常规" : string.Join(" · ", parts);
    }

    internal TextParagraph ParagraphProperties(TextParagraph paragraph) => paragraph with
    {
        Id = Guid.Empty, NativeParagraphId = null, Runs = [], Bookmarks = [], Links = [], Fields = [],
        Numbering = paragraph.Numbering is { } numbering ? numbering with { ListId = ListKey(numbering.ListId) } : null
    };

    internal TextParagraph? TransferParagraphProperties(TextParagraph paragraph, Guid id, WordReviewContent destination)
    {
        if (paragraph.StyleId is { } style && destination.Document.Styles?.ParagraphStyles.Any(item => item.Id == style) != true)
            return null;
        var numbering = paragraph.Numbering;
        if (numbering is not null && !destination._listIds.ContainsKey(numbering.ListId))
        {
            if (!destination._nativeListIds.TryGetValue(ListKey(numbering.ListId), out Guid native)) return null;
            numbering = numbering with { ListId = native };
        }
        return TextStructureRevisions.Properties(paragraph) with { Id = id, Numbering = numbering };
    }

    internal TextListAssignment? PlaceNumbering(TextListAssignment? numbering, WordReviewContent destination)
    {
        if (numbering is null || destination._listIds.ContainsKey(numbering.ListId)) return numbering;
        Guid logical = ListKey(numbering.ListId);
        if (!destination._nativeListIds.TryGetValue(logical, out Guid native))
            throw new InvalidOperationException("目标版本缺少该段落的编号样式，请核对文档版式冲突。");
        return numbering with { ListId = native };
    }

    internal static TextParagraph ParagraphValue(TextParagraph paragraph) =>
        paragraph with { Id = Guid.Empty, NativeParagraphId = null, Runs = TextNavigation.JoinPlainRuns(paragraph.Runs) };

    internal static TextTable TableProperties(TextTable table) => table with
    {
        Id = Guid.Empty, AfterParagraphId = null, ParentCellId = null, Rows = [], VerticalMerges = []
    };

    internal static TextTableRow RowProperties(TextTableRow row) => row with { Id = Guid.Empty, Cells = [] };
    internal static TextTableCell CellProperties(TextTableCell cell) => cell with { Id = Guid.Empty, Paragraphs = [] };

    internal static bool SameGrid(TextTable left, TextTable right) =>
        left.ColumnWidths.Length == right.ColumnWidths.Length && left.VerticalMerges.SequenceEqual(right.VerticalMerges) &&
        left.Rows.Length == right.Rows.Length && left.Rows.Zip(right.Rows).All(pair =>
            pair.First.Cells.Select(cell => cell.ColumnSpan).SequenceEqual(pair.Second.Cells.Select(cell => cell.ColumnSpan)));

    internal static bool SameTable(TextTable left, TextTable right) => SameGrid(left, right) &&
        Same(TableProperties(left), TableProperties(right)) && left.Rows.Zip(right.Rows).All(rows =>
            Same(RowProperties(rows.First), RowProperties(rows.Second)) && rows.First.Cells.Zip(rows.Second.Cells).All(cells =>
                Same(CellProperties(cells.First), CellProperties(cells.Second)) &&
                cells.First.Paragraphs.Length == cells.Second.Paragraphs.Length && cells.First.Paragraphs.Zip(cells.Second.Paragraphs)
                    .All(paragraphs => Same(ParagraphValue(paragraphs.First), ParagraphValue(paragraphs.Second)))));

    internal TextDocument Settings(Func<Guid, Guid>? paragraphKey = null, bool omitSectionFormats = false)
    {
        Guid Paragraph(Guid id) => paragraphKey?.Invoke(id) ?? id;
        TextRangePoint Point(TextRangePoint point) => point with { ParagraphId = Paragraph(point.ParagraphId) };
        var source = omitSectionFormats ? WordReviewSections.WithoutFormats(Document) : Document;
        return source with
        {
            Id = Guid.Empty, Paragraphs = [], Tables = [], Assets = ImmutableDictionary<Guid, RasterAsset>.Empty,
            Revisions = [], StructureRevisions = [], CommentThreads = [], TrackTextRevisions = false,
            SectionBreaks = [.. source.SectionBreaks.Select(section => section with { AfterParagraphId = Paragraph(section.AfterParagraphId) })],
            FieldSpans = [.. Document.FieldSpans.Select(field => field with { Id = Guid.Empty, Start = Point(field.Start), End = Point(field.End) })],
            EditableRanges = [.. Document.EditableRanges.Select(range => range with { Id = Guid.Empty, Start = Point(range.Start), End = Point(range.End) })],
            Notes = [.. Document.Notes.Select(note => note with { Id = Guid.Empty, ParagraphId = Paragraph(note.ParagraphId) })],
            ListStyles = [.. Document.ListStyles.Select(style => style with { Id = _styleIds[style.Id] })],
            Lists = [.. Document.Lists.Select(list => list with { Id = ListKey(list.Id), StyleId = _styleIds[list.StyleId] })],
            NumberingStyles = [.. Document.NumberingStyles.Select(style => style with { ListId = ListKey(style.ListId) })]
        };
    }

    private Guid ListKey(Guid id) => _listIds.GetValueOrDefault(id, id);

    private static Dictionary<Guid, Guid> ReviewIds(IEnumerable<Guid> ids, string kind) =>
        ids.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => StableIds.From("word-version-review", FormattableString.Invariant($"{kind}:{item.index}")));

    internal static bool Same<T>(T first, T second) where T : class
    {
        if (EqualityComparer<T>.Default.Equals(first, second)) return true;
        var metadata = (JsonTypeInfo<T>)DocumentJson.Default.GetTypeInfo(typeof(T))!;
        return JsonElement.DeepEquals(JsonSerializer.SerializeToElement(first, metadata), JsonSerializer.SerializeToElement(second, metadata));
    }
}
