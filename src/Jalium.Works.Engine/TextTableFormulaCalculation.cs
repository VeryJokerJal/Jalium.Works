using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal sealed partial class TextTableFormulaCalculation(TextDocument document, CancellationToken token)
{
    private static readonly CultureInfo DefaultCulture = CultureInfo.GetCultureInfo("en-US");
    private readonly Dictionary<Guid, TableContext> _tables = [];
    private readonly Dictionary<Guid, FormulaField> _fields = [];
    private readonly Dictionary<Guid, FieldResult> _results = [];
    private readonly Dictionary<Guid, FormulaValue> _cellValues = [];
    private readonly HashSet<Guid> _evaluating = [];
    private Dictionary<string, (TextParagraph Paragraph, ParagraphBookmark Mark, TableContext? Table)>? _bookmarks;
    private int _remaining = 4_000_000, _evaluationDepth;

    internal static TextDocument Refresh(TextDocument document, CancellationToken token = default, ISet<Guid>? changedFields = null)
    {
        if (document.EditingProtection?.IsActive == true || document.Tables.IsEmpty) return document;
        var calculation = new TextTableFormulaCalculation(document, token);
        calculation.IndexFields();
        return calculation._fields.Count == 0 ? document : calculation.ProjectResults(changedFields);
    }

    internal static CultureInfo Culture(TextDocument document, TextParagraph paragraph)
    {
        if ((paragraph.Proofing?.Language ?? document.Proofing?.DefaultLanguage) is not { Length: > 0 } name) return DefaultCulture;
        try { return CultureInfo.GetCultureInfo(name); }
        catch (CultureNotFoundException) { return DefaultCulture; }
    }

    private void IndexFields()
    {
        var revisions = document.Revisions.ToLookup(revision => revision.ParagraphId);
        foreach (var table in document.Tables)
        {
            token.ThrowIfCancellationRequested();
            if (!table.Rows.Any(row => row.Cells.Any(cell => cell.Paragraphs.Any(paragraph =>
                paragraph.Fields.Any(field => !field.Definition.Locked && TextTableFormulaCode.IsFormula(field.Definition))))))
                continue;
            var context = Table(table);
            foreach (var slot in context.Grid.Owners())
            {
                foreach (var paragraph in slot.Cell.Paragraphs)
                {
                    if (paragraph.Fields.IsEmpty) continue;
                    var culture = Culture(document, paragraph);
                    foreach (var field in paragraph.Fields)
                    {
                        if (field.Definition.Locked || !field.ResultFields.IsEmpty || TextFields.OverlapsInlineObject(paragraph, field) ||
                            revisions[paragraph.Id].Any(revision => revision.Start < field.Start + field.Length &&
                                revision.Start + revision.Length > field.Start)) continue;
                        if (TextTableFormulaCode.Parse(field.Definition, culture) is { } code)
                            _fields.Add(field.Id, new(context, slot, paragraph, field, code, culture));
                    }
                }
            }
        }
    }

    private FieldResult Calculate(FormulaField entry)
    {
        if (_results.TryGetValue(entry.Field.Id, out var cached)) return cached;
        if (_evaluating.Count >= 96) return new(FormulaValue.Error("#NUM!"), "#NUM!");
        if (!_evaluating.Add(entry.Field.Id)) return new(FormulaValue.Error("#CYCLE!"), "#CYCLE!");
        try
        {
            var value = Evaluate(entry, entry.Code.Root);
            string text = value.Kind == FormulaValueKind.Error ? value.Text! : entry.Code.Format(value.Number, entry.Culture);
            var result = new FieldResult(value, text);
            _results.Add(entry.Field.Id, result);
            return result;
        }
        finally { _evaluating.Remove(entry.Field.Id); }
    }

    private FormulaValue ReadCell(TextTableSlot slot)
    {
        if (_cellValues.TryGetValue(slot.Cell.Id, out var cached)) return cached;
        var paragraphs = slot.Cell.Paragraphs;
        if (paragraphs.Length != 1) return FormulaValue.Blank;
        var paragraph = paragraphs[0];
        var value = ReadSpan(paragraph, 0, paragraph.Text.Length);
        _cellValues.TryAdd(slot.Cell.Id, value);
        return value;
    }

    private FormulaValue ReadSpan(TextParagraph paragraph, int start, int length)
    {
        string text = paragraph.Text;
        int end = start + length, position = start;
        StringBuilder? value = null;
        foreach (var field in paragraph.Fields)
        {
            if (field.Start < start || field.Start + field.Length > end || !_fields.TryGetValue(field.Id, out var entry)) continue;
            var result = Calculate(entry);
            if (result.Value.Kind == FormulaValueKind.Error) return result.Value;
            value ??= new StringBuilder(length + 8);
            value.Append(text, position, field.Start - position).Append(result.Text);
            position = field.Start + field.Length;
        }
        if (value is not null) value.Append(text, position, end - position);
        string displayed = value?.ToString() ?? text.Substring(start, length);
        return TextTableNumbers.TryRead(displayed, Culture(document, paragraph), out double number)
            ? FormulaValue.Numeric(number) : FormulaValue.Blank;
    }

    private TableContext Table(TextTable table)
    {
        if (!_tables.TryGetValue(table.Id, out var context)) _tables.Add(table.Id, context = new(table));
        return context;
    }

    private Dictionary<string, (TextParagraph Paragraph, ParagraphBookmark Mark, TableContext? Table)> ReadBookmarks()
    {
        var bookmarks = new Dictionary<string, (TextParagraph, ParagraphBookmark, TableContext?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var paragraph in document.Paragraphs)
            foreach (var mark in paragraph.Bookmarks) bookmarks.TryAdd(mark.Name, (paragraph, mark, null));
        foreach (var table in document.Tables)
            foreach (var paragraph in table.Rows.SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs))
                foreach (var mark in paragraph.Bookmarks) bookmarks.TryAdd(mark.Name, (paragraph, mark, Table(table)));
        return bookmarks;
    }

    private bool Spend()
    {
        if ((_remaining & 255) == 0) token.ThrowIfCancellationRequested();
        return _remaining > 0 && --_remaining > 0;
    }

    private TextDocument ProjectResults(ISet<Guid>? changedFields)
    {
        var updates = new Dictionary<Guid, TextParagraph>();
        var changes = new Dictionary<Guid, List<CacheChange>>();
        foreach (var group in _fields.Values.GroupBy(entry => entry.Paragraph.Id))
        {
            token.ThrowIfCancellationRequested();
            var paragraph = group.First().Paragraph;
            var original = paragraph;
            // Descending indexes keep each pending field at its original coordinates.
            foreach (var entry in group.Reverse())
            {
                var field = entry.Field;
                string result = Calculate(entry).Text;
                bool textChanged = !paragraph.Text.AsSpan(field.Start, field.Length).SequenceEqual(result);
                if (!textChanged && field.Definition.HasResult && !field.Definition.Dirty) continue;
                if (textChanged)
                {
                    if (!changes.TryGetValue(group.Key, out var ranges)) changes.Add(group.Key, ranges = []);
                    ranges.Add(new(field.Start, field.Length, result.Length));
                }
                paragraph = TextFields.ReplaceResult(paragraph, field, result, textChanged);
                changedFields?.Add(field.Id);
            }
            if (!ReferenceEquals(original, paragraph)) updates.Add(group.Key, paragraph);
        }
        if (updates.Count == 0) return document;

        var tables = document.Tables.ToBuilder();
        for (int tableIndex = 0; tableIndex < tables.Count; tableIndex++)
        {
            var table = tables[tableIndex];
            if (!_tables.ContainsKey(table.Id)) continue;
            var rows = table.Rows.ToBuilder();
            bool changed = false;
            for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            {
                var row = rows[rowIndex];
                ImmutableArray<TextTableCell>.Builder? cells = null;
                for (int index = 0; index < row.Cells.Length; index++)
                {
                    var cell = row.Cells[index];
                    if (!cell.Paragraphs.Any(paragraph => updates.ContainsKey(paragraph.Id))) continue;
                    (cells ??= row.Cells.ToBuilder())[index] = cell with
                    {
                        Paragraphs = [.. cell.Paragraphs.Select(paragraph => updates.GetValueOrDefault(paragraph.Id, paragraph))]
                    };
                }
                if (cells is null) continue;
                rows[rowIndex] = row with { Cells = cells.MoveToImmutable() };
                changed = true;
            }
            if (changed) tables[tableIndex] = table with { Rows = rows.MoveToImmutable() };
        }
        var updated = document with { Tables = tables.MoveToImmutable() };
        return changes.Count == 0 ? updated : updated with
        {
            Notes = Map(document.Notes, note => note with { Offset = Point(note.ParagraphId, note.Offset) }),
            EditableRanges = Map(document.EditableRanges, range => range with
            {
                Start = range.Start with { Offset = Point(range.Start.ParagraphId, range.Start.Offset) },
                End = range.End with { Offset = Point(range.End.ParagraphId, range.End.Offset, end: range.End != range.Start) }
            }),
            Revisions = Map(document.Revisions, revision =>
            {
                int start = Point(revision.ParagraphId, revision.Start);
                int end = revision.Length == 0 ? start : Point(revision.ParagraphId, revision.Start + revision.Length, end: true);
                return revision with { Start = start, Length = Math.Max(0, end - start) };
            }),
            CommentThreads = Map(document.CommentThreads, thread =>
            {
                var anchor = thread.Anchor;
                if (!anchor.CanLocate || !changes.TryGetValue(anchor.ParagraphId, out var ranges)) return thread;
                int start = Point(anchor.ParagraphId, anchor.Start);
                int end = Point(anchor.ParagraphId, anchor.Start + anchor.Length, end: true);
                bool edited = ranges.Any(change => change.Start < anchor.Start + anchor.Length && change.End > anchor.Start);
                return thread with { Anchor = anchor with { Start = start, Length = Math.Max(0, end - start),
                    State = edited ? TextCommentAnchorState.Edited : anchor.State } };
            })
        };

        int Point(Guid paragraph, int offset, bool end = false)
        {
            if (!changes.TryGetValue(paragraph, out var ranges)) return offset;
            foreach (var change in ranges)
            {
                if (offset < change.Start || offset == change.Start && end) continue;
                if (offset >= change.End) offset += change.NewLength - change.OldLength;
                else if (offset > change.Start) offset = change.Start + (end ? change.NewLength : 0);
            }
            return offset;
        }
    }

    private static ImmutableArray<T> Map<T>(ImmutableArray<T> values, Func<T, T> replace) =>
        values.IsEmpty ? values : [.. values.Select(replace)];

    private sealed class TableContext(TextTable table)
    {
        internal TextTable Table { get; } = table;
        internal TextTableGrid Grid { get; } = new(table);
    }

    private sealed record FormulaField(TableContext Table, TextTableSlot Slot, TextParagraph Paragraph, TextField Field,
        TextTableFormulaCode Code, CultureInfo Culture);

    private readonly record struct FieldResult(FormulaValue Value, string Text);
    private readonly record struct CacheChange(int Start, int OldLength, int NewLength)
    {
        internal int End => Start + OldLength;
    }
}
