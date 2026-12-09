using System.Collections.Immutable;
using System.Globalization;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>The committed change and its new logical caret, measured in UTF-16 units.</summary>
public sealed record WordTextEditResult(EditResult Change, TextRangePoint Caret);

public static partial class WordSdk
{
    /// <summary>Replaces a grapheme-aligned range in the body or one table cell. Newlines create paragraphs.</summary>
    public static WordTextEditResult ReplaceText(WorksSession session, TextRangePoint start, TextRangePoint end, string text,
        long? revision = null, string revisionAuthor = "Works SDK")
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not TextDocument document) throw new ArgumentException("文字编辑需要 Word 会话。", nameof(session));
        var prepared = WordTextEditing.Prepare(document, start, end, text, revisionAuthor);
        return CommitSelectionEdit(session, snapshot, prepared);
    }

    /// <summary>Replaces the selected source ranges together in the current document revision.</summary>
    public static WordTextEditResult ReplaceSelection(WorksSession session, WordPageTextSelection selection, string text,
        string revisionAuthor = "Works SDK")
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot();
        return CommitSelectionEdit(session, snapshot, WordTextEditing.PrepareSelection(snapshot, selection, text, revisionAuthor));
    }

    private static WordTextEditResult CommitSelectionEdit(WorksSession session, DocumentSnapshot snapshot, WordTextEditing.Plan plan)
    {
        var result = plan.Edit is { } edit
            ? session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "word.text", [edit]))
            : new EditResult(snapshot.Revision, false, []);
        return new(result, plan.Caret);
    }
}

internal static class WordTextEditing
{
    internal readonly record struct Plan(DocumentEdit? Edit, TextRangePoint Caret);
    private sealed record Story(ImmutableArray<TextParagraph> Paragraphs, TextTable? Table = null, TextTableSlot? Slot = null)
    {
        internal Guid? Cell => Slot?.Cell.Id;
    }

    internal static Plan Prepare(TextDocument document, TextRangePoint start, TextRangePoint end, string text,
        string author, bool softLine = false, WordCharacterFormatChange? typingFormat = null, bool markedBreaks = false)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        ArgumentNullException.ThrowIfNull(text);
        if (!TextRevisions.IsAuthor(author)) throw new ArgumentException("请输入有效的修订作者。", nameof(author));
        text = text.ReplaceLineEndings("\n");
        XmlConvert.VerifyXmlChars(markedBreaks ? text.Replace('\v', '\n') : text);

        var story = FindStory(document, start.ParagraphId) ?? throw new EditConflictException("光标所在的段落已经移除。");
        int first = Index(story, start.ParagraphId), last = Index(story, end.ParagraphId);
        if (last < 0) throw new InvalidOperationException("请选择同一正文区域或同一单元格中的文字。");
        if ((first, start.Offset).CompareTo((last, end.Offset)) > 0)
            (first, last, start, end) = (last, first, end, start);
        var head = story.Paragraphs[first];
        var tail = story.Paragraphs[last];
        RequireBoundary(head.Text, start.Offset);
        RequireBoundary(tail.Text, end.Offset);
        var inherited = FormatAt(head, start.Offset);
        var format = typingFormat?.Apply(inherited) ?? inherited;

        if (first == last && (softLine || !text.Contains('\n')))
        {
            if (markedBreaks) text = text.Replace('\v', '\n');
            int length = end.Offset - start.Offset;
            if (head.Text.AsSpan(start.Offset, length).SequenceEqual(text))
                return new(null, end);
            CheckInline(head, start.Offset, end.Offset);
            if ((long)head.Text.Length - length + text.Length > DocumentValidation.MaximumParagraphCharacters)
                throw new InvalidDataException("编辑后的段落超出文字容量。");
            string next = head.Text[..start.Offset] + text + head.Text[end.Offset..];
            var caret = new TextRangePoint(head.Id, Snap(next, start.Offset + text.Length, forward: true));
            var edit = new ReviseText(head.Id, start.Offset, length, text.Length == 0 ? [] : [new TextRun(text, format)],
                author, DateTimeOffset.UtcNow, Guid.NewGuid()) { RespectTracking = true, MergeAdjacentRuns = true };
            return new(edit, caret);
        }

        return ReplaceParagraphs(document, story, first, last, start, end, text, format, author, markedBreaks);
    }

    internal static Plan PrepareSelection(DocumentSnapshot snapshot, WordPageTextSelection selection, string text,
        string author, bool softLine = false)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(text);
        if (!TextRevisions.IsAuthor(author)) throw new ArgumentException("请输入有效的修订作者。", nameof(author));
        selection.RequireSnapshot(snapshot);
        if (selection.IsEmpty) throw new ArgumentException("请选择需要替换的文字。", nameof(selection));
        var document = (TextDocument)snapshot.Document;

        var ranges = new List<WordTextRange>();
        foreach (var range in selection.Ranges)
        {
            if (ranges.Count > 0 && ranges[^1].End == range.Start)
                ranges[^1] = ranges[^1] with { End = range.End };
            else
                ranges.Add(range);
        }

        var first = ranges[0];
        if (ranges.Count == 1) return Prepare(document, first.Start, first.End, text, author, softLine);

        string replacement = text.ReplaceLineEndings("\n");
        XmlConvert.VerifyXmlChars(replacement);
        if (ranges.Count <= ReplaceTextRanges.MaximumRanges && (softLine || !replacement.Contains('\n')) &&
            ranges.All(range => range.Start.ParagraphId == range.End.ParagraphId))
        {
            var paragraphs = TextComments.Paragraphs(document).ToDictionary(paragraph => paragraph.Id);
            var replacements = ranges.Select(range => new TextRangeReplacement(range.Start.ParagraphId, range.Start.Offset,
                paragraphs[range.Start.ParagraphId].Text[range.Start.Offset..range.End.Offset], replacement)).ToImmutableArray();
            if (replacements.All(range => range.Original == range.Replacement)) return new(null, first.End);
            var edit = new ReplaceTextRanges(replacements, author, DateTimeOffset.UtcNow);
            var edited = (TextDocument)edit.ApplyChecked(document);
            var paragraph = TextComments.Paragraphs(edited).First(item => item.Id == first.Start.ParagraphId);
            return new(edit, first.Start with { Offset = Snap(paragraph.Text, first.Start.Offset + replacement.Length, forward: true) });
        }

        // Plan structural changes in reverse source order so later edits cannot shift earlier endpoints.
        var commands = ImmutableArray.CreateBuilder<DocumentEdit>();
        TextRangePoint caret = first.End;
        for (int index = ranges.Count - 1; index >= 0; index--)
        {
            var range = ranges[index];
            var step = Prepare(document, range.Start, range.End, replacement, author, softLine);
            caret = step.Caret;
            if (step.Edit is not { } edit) continue;
            document = (TextDocument)edit.ApplyChecked(document);
            commands.Add(edit);
        }
        return new(commands.Count == 0 ? null : new EditBatch(commands.ToImmutable()), caret);
    }

    internal static TextRangePoint? Adjacent(TextDocument document, TextRangePoint point, bool forward)
    {
        var story = FindStory(document, point.ParagraphId);
        if (story is null) return null;
        int index = Index(story, point.ParagraphId);
        var text = story.Paragraphs[index].Text;
        RequireBoundary(text, point.Offset);
        int toward = forward ? point.Offset + 1 : point.Offset - 1;
        if (toward >= 0 && toward <= text.Length)
            return point with { Offset = Snap(text, toward, forward) };
        int neighbor = index + (forward ? 1 : -1);
        return neighbor >= 0 && neighbor < story.Paragraphs.Length
            ? new(story.Paragraphs[neighbor].Id, forward ? 0 : story.Paragraphs[neighbor].Text.Length) : null;
    }

    internal static (TextRangePoint First, TextRangePoint Last)? StoryEdges(TextDocument document, TextRangePoint point)
    {
        var story = FindStory(document, point.ParagraphId);
        return story is null ? null :
            (new(story.Paragraphs[0].Id, 0), new(story.Paragraphs[^1].Id, story.Paragraphs[^1].Text.Length));
    }

    internal static TextRangePoint? RetainCaret(TextDocument previous, TextDocument current, TextRangePoint point)
    {
        var old = FindStory(previous, point.ParagraphId);
        var next = FindStory(current, point.ParagraphId);
        if (old is null || next is null) return null;
        string earlier = old.Paragraphs[Index(old, point.ParagraphId)].Text;
        string later = next.Paragraphs[Index(next, point.ParagraphId)].Text;
        var (from, past, inserted) = TextNavigation.ChangedRange(earlier, later);
        int offset = point.Offset < from ? point.Offset : point.Offset >= past ? point.Offset + inserted - past : inserted;
        return point with { Offset = Snap(later, Math.Clamp(offset, 0, later.Length), forward: true) };
    }

    private static Plan ReplaceParagraphs(TextDocument document, Story story, int first, int last,
        TextRangePoint start, TextRangePoint end, string text, TextFormat format, string author, bool markedBreaks)
    {
        if (document.TrackTextRevisions)
            return ReplaceTrackedParagraphs(story.Paragraphs, first, last, start.Offset, end.Offset, text, format, author, markedBreaks);
        if (document.EditingProtection is { IsActive: true })
            throw new InvalidOperationException("当前编辑限制保护了段落边界。");
        var affected = story.Paragraphs.Skip(first).Take(last - first + 1).Select(item => item.Id).ToHashSet();
        var removed = story.Paragraphs.Skip(first + 1).Take(last - first).Select(item => item.Id).ToHashSet();
        if (document.Revisions.Any(item => affected.Contains(item.ParagraphId)) ||
            document.SectionBreaks.Any(item => affected.Contains(item.AfterParagraphId)) ||
            document.Figures.Any(item => removed.Contains(item.AnchorParagraphId)) ||
            document.Tables.Any(table => table.ParentCellId == story.Cell && table.AfterParagraphId is { } anchor &&
                affected.Contains(anchor) && anchor != end.ParagraphId) ||
            document.Notes.Any(note => Moves(note.ParagraphId, note.Offset)) ||
            document.CommentThreads.Any(thread => thread.Anchor.CanLocate &&
                Moves(thread.Anchor.ParagraphId, thread.Anchor.Start + thread.Anchor.Length)) ||
            TextNavigation.Bookmarks(document).Any(bookmark => Moves(bookmark.Start.ParagraphId, bookmark.Start.Offset) ||
                Moves(bookmark.End.ParagraphId, bookmark.End.Offset)))
            throw new InvalidOperationException("此段落边界带有表格、分节、修订或注释锚点。可在段内编辑文字。");

        var sourceHead = story.Paragraphs[first];
        var sourceTail = story.Paragraphs[last];
        CheckInline(sourceHead, start.Offset, first == last ? end.Offset : sourceHead.Text.Length);
        if (first != last) CheckInline(sourceTail, 0, end.Offset);
        for (int index = first + 1; index < last; index++)
            CheckInline(story.Paragraphs[index], 0, story.Paragraphs[index].Text.Length);

        var prefix = WordRichPastePreview.Trim(sourceHead, 0, start.Offset, prefix: true);
        var suffix = WordRichPastePreview.Trim(sourceTail, end.Offset, sourceTail.Text.Length, prefix: false);
        if (first == last)
        {
            var ids = prefix.Links.Select(link => link.Id).ToHashSet();
            suffix = suffix with { Links = [.. suffix.Links.Select(link => ids.Contains(link.Id) ? link with { Id = Guid.NewGuid() } : link)] };
        }

        string[] lines = text.Split('\n');
        var replacement = ImmutableArray.CreateBuilder<TextParagraph>(lines.Length);
        for (int index = 0; index < lines.Length; index++)
        {
            var line = markedBreaks ? lines[index].Replace('\v', '\n') : lines[index];
            var runs = line.Length == 0 ? ImmutableArray<TextRun>.Empty : [new TextRun(line, format)];
            if (index == 0)
                replacement.Add(prefix with { Runs = prefix.Runs.AddRange(runs) });
            else
                replacement.Add(sourceHead with
                {
                    Id = Guid.NewGuid(), Runs = runs, Links = [], Bookmarks = [], Fields = [],
                    Pagination = sourceHead.Pagination is { } pagination ? pagination with { PageBreakBefore = null } : null
                });
        }
        var ending = replacement[^1];
        var combined = WordRichPastePreview.Join(ending, suffix);
        int offset = Snap(combined.Text, ending.Text.Length, forward: true);
        var caret = new TextRangePoint(combined.Id, offset);
        replacement[^1] = combined;
        for (int index = 0; index < replacement.Count; index++)
            if (replacement[index].Runs.IsEmpty) replacement[index] = replacement[index] with { Runs = [new TextRun("", format)] };
        var newParagraphs = replacement.MoveToImmutable();
        var anchors = ImmutableDictionary.CreateBuilder<Guid, Guid?>();
        if (ending.Id != end.ParagraphId)
        {
            foreach (var table in document.Tables.Where(table => table.ParentCellId == story.Cell && table.AfterParagraphId == end.ParagraphId))
            {
                // A child table's anchor in a merged cell follows the last surviving source paragraph.
                if (story.Cell is not null && first != last) anchors[table.Id] = sourceHead.Id;
                else if (table.FloatingPosition is null) anchors[table.Id] = ending.Id;
            }
        }
        return new(new ReplaceTextParagraphSpan(start.ParagraphId, end.ParagraphId, newParagraphs, story.Table?.Id,
            story.Cell, author, DateTimeOffset.UtcNow) { TableAnchors = anchors.ToImmutable() }, caret);

        bool Moves(Guid paragraph, int offset) =>
            removed.Contains(paragraph) || paragraph == start.ParagraphId && offset >= start.Offset;
    }

    private static Plan ReplaceTrackedParagraphs(ImmutableArray<TextParagraph> paragraphs, int first, int last,
        int start, int end, string value, TextFormat format, string author, bool markedBreaks)
    {
        var lines = value.Split('\n');
        if (lines.Length - 1 + last - first > TextRevisions.Maximum)
            throw new InvalidDataException("要修改的段落边界超出修订容量。");
        var edits = ImmutableArray.CreateBuilder<DocumentEdit>();
        var at = DateTimeOffset.UtcNow;
        for (int index = first; index <= last; index++)
        {
            var paragraph = paragraphs[index];
            int from = index == first ? start : 0;
            int to = index == last ? end : paragraph.Text.Length;
            int length = to - from;
            if (length > 0) edits.Add(new ReviseText(paragraph.Id, from, length, [], author, at, Guid.NewGuid()) { RespectTracking = true });
        }
        for (int index = first; index < last; index++)
            edits.Add(new DeleteTextParagraphBoundary(paragraphs[index].Id, paragraphs[index + 1].Id, author, at, Guid.NewGuid()));

        var tail = paragraphs[last];
        int caret = start;
        for (int index = 0; index < lines.Length; index++)
        {
            string line = markedBreaks ? lines[index].Replace('\v', '\n') : lines[index];
            if (line.Length > 0)
                edits.Add(new ReviseText(tail.Id, caret, 0, [new TextRun(line, format)], author, at, Guid.NewGuid())
                    { RespectTracking = true, MergeAdjacentRuns = true });
            caret += line.Length;
            if (index + 1 == lines.Length) continue;
            edits.Add(new InsertTextParagraphBoundary(tail.Id, caret, Guid.NewGuid(), author, at, Guid.NewGuid()));
            caret = 0;
        }
        string lastText = (markedBreaks ? lines[^1].Replace('\v', '\n') : lines[^1]) + tail.Text[end..];
        if (lines.Length == 1) lastText = paragraphs[first].Text[..start] + lastText;
        var point = new TextRangePoint(tail.Id, Snap(lastText, caret, forward: true));
        return new(new EditBatch(edits.ToImmutable()), point);
    }

    private static Story? FindStory(TextDocument document, Guid paragraph)
    {
        if (document.Paragraphs.Any(item => item.Id == paragraph)) return new(document.Paragraphs);
        foreach (var table in document.Tables)
        foreach (var row in table.Rows)
        foreach (var cell in row.Cells)
            if (cell.Paragraphs.Any(item => item.Id == paragraph) && WordTableStructure.LocateCell(table, cell.Id, default) is { } slot)
                return new(cell.Paragraphs, table, slot);
        return null;
    }

    private static int Index(Story story, Guid paragraph) =>
        DocumentValidation.FindIndex(story.Paragraphs, item => item.Id == paragraph);

    internal static TextFormat FormatAt(TextParagraph paragraph, int offset)
    {
        var pieces = TextRevisions.Partition(paragraph.Runs, offset, offset);
        return pieces.Before.LastOrDefault(run => run is { Picture: null, Equation: null, ContentControl: null })?.Format ??
            pieces.After.FirstOrDefault(run => run is { Picture: null, Equation: null, ContentControl: null })?.Format ??
            paragraph.Runs.FirstOrDefault(run => run is { Picture: null, Equation: null, ContentControl: null })?.Format ?? new();
    }

    private static void CheckInline(TextParagraph paragraph, int start, int end)
    {
        if (paragraph.Fields.Any(field => field.Start < end && start < field.Start + field.Length) ||
            TextNavigation.Segments(paragraph).Any(item => item.Run.Picture is not null && start < item.Offset && item.Offset < end ||
                (item.Run.Equation is not null || item.Run.ContentControl is not null) && start <= item.Offset && item.Offset < end))
            throw new InvalidOperationException("请选择图片、公式、内容控件与域结果之外的文字。");
    }

    private static void RequireBoundary(string text, int offset)
    {
        if ((uint)offset > (uint)text.Length || offset != text.Length && Array.BinarySearch(StringInfo.ParseCombiningCharacters(text), offset) < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "文字位置必须落在完整字素的边界。");
    }

    private static int Snap(string text, int offset, bool forward)
    {
        if (offset == text.Length) return offset;
        int[] elements = StringInfo.ParseCombiningCharacters(text);
        int index = Array.BinarySearch(elements, offset);
        if (index >= 0) return offset;
        int next = ~index;
        return forward ? next == elements.Length ? text.Length : elements[next] : elements[next - 1];
    }
}
