using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

public enum TextRevisionKind { Insertion, Deletion, Formatting, MoveFrom, MoveTo }

/// <summary>A pending text change at a UTF-16 range in the final view of a paragraph.</summary>
public sealed record TextRevision(Guid Id, TextRevisionKind Kind, Guid ParagraphId, int Start, int Length,
    string Author, DateTimeOffset? At, ImmutableArray<TextRun> PreviousRuns, Guid? MoveId = null)
{
    /// <summary>The physical paragraph owning hidden text that ends at a pending deleted paragraph mark.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PartitionId { get; init; }
}

public sealed record SetTextRevisionTracking(bool Enabled) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];
    internal override OfficeDocument Apply(OfficeDocument document) => document is TextDocument text
        ? text.TrackTextRevisions == Enabled ? text : text with { TrackTextRevisions = Enabled }
        : throw new InvalidOperationException("当前文档不支持文字修订。");
}

public sealed record ReviseText(Guid ParagraphId, int Start, int Length, ImmutableArray<TextRun> Replacement,
    string Author, DateTimeOffset At, Guid ChangeId) : DocumentEdit
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RespectTracking { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MergeAdjacentRuns { get; init; }

    public override ImmutableArray<Guid> Targets => [ParagraphId];
    internal override OfficeDocument Apply(OfficeDocument document) => document is TextDocument text
        ? TextRevisions.Edit(text, ParagraphId, Start, Length, Replacement, Author, At, ChangeId, !RespectTracking || text.TrackTextRevisions,
            MergeAdjacentRuns)
        : throw new InvalidOperationException("当前文档不支持文字修订。");
}

public sealed record MoveTextWithRevision(Guid SourceParagraphId, int Start, int Length, Guid DestinationParagraphId,
    int Destination, string Author, DateTimeOffset At, Guid MoveId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SourceParagraphId, DestinationParagraphId];
    internal override OfficeDocument Apply(OfficeDocument document) => document is TextDocument text
        ? TextRevisions.Move(text, this) : throw new InvalidOperationException("当前文档不支持文字修订。");
}

public sealed record ReviewTextRevisions(ImmutableArray<Guid> RevisionIds, bool Accept) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => RevisionIds;
    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持文字修订。");
        if (text.StructureRevisions.IsEmpty) return TextRevisions.Review(text, RevisionIds, Accept);
        if (RevisionIds.IsDefault || RevisionIds.Length > 2 * TextRevisions.Maximum)
            throw new InvalidDataException("所选修订数量无效。");
        var requested = RevisionIds.ToHashSet();
        var inlines = text.Revisions.Where(item => requested.Contains(item.Id)).Select(item => item.Id).ToImmutableArray();
        if (inlines.Length + text.StructureRevisions.Count(item => requested.Contains(item.Id)) != requested.Count)
            throw new EditConflictException("所选修订已发生变化，请刷新审阅列表。");
        if (requested.Count == 0) return text;
        if (TextParagraphBoundaries.Present(text)) return TextParagraphBoundaries.Review(text, requested, Accept);
        var reviewed = TextRevisions.Review(text, inlines, Accept);
        return TextStructureRevisions.Review(reviewed, requested, Accept);
    }
}

internal static class TextRevisions
{
    internal const int Maximum = 8192;
    private const int MaximumStoredCharacters = 2_000_000;

    internal static void Validate(TextDocument document)
    {
        var revisions = document.Revisions;
        if (revisions.IsDefault || revisions.Length > Maximum) Fail();
        if (revisions.IsEmpty) return;
        var paragraphs = TextComments.Paragraphs(document).ToDictionary(paragraph => paragraph.Id, paragraph => paragraph.Text);
        var ids = new HashSet<Guid>();
        long stored = 0;
        foreach (var revision in revisions)
        {
            if (revision is null || !paragraphs.TryGetValue(revision.ParagraphId, out var text))
                throw new InvalidDataException("修订缺少段落位置。");
            if (revision.Id == Guid.Empty || !ids.Add(revision.Id) || !IsAuthor(revision.Author) ||
                !TextComments.ValidRange(text, revision.Start, revision.Length) ||
                !Enum.IsDefined(revision.Kind) || (revision.Kind is TextRevisionKind.MoveFrom or TextRevisionKind.MoveTo) != revision.MoveId.HasValue ||
                revision.MoveId == Guid.Empty || revision.PreviousRuns.IsDefault || revision.PreviousRuns.Any(run => !IsTextRun(run))) Fail();
            string previous = RunText(revision.PreviousRuns);
            stored += previous.Length;
            if (stored > MaximumStoredCharacters || (revision.Kind switch
            {
                TextRevisionKind.Deletion or TextRevisionKind.MoveFrom => revision.Length != 0 || previous.Length == 0,
                TextRevisionKind.Formatting => previous.Length == 0 || !text.AsSpan(revision.Start, revision.Length).SequenceEqual(previous),
                _ => revision.Length == 0 || !revision.PreviousRuns.IsEmpty
            })) Fail();
        }
        foreach (var group in revisions.GroupBy(revision => revision.ParagraphId))
        {
            int start = 0, end = 0;
            foreach (var span in group.OrderBy(item => item.Start).ThenBy(item => item.Length))
            {
                if (span.Start < end && (span.Length > 0 || span.Start > start)) Fail();
                if (span.Length == 0) continue;
                start = span.Start;
                end = span.Start + span.Length;
            }
        }
        foreach (var group in revisions.Where(revision => revision.MoveId.HasValue).GroupBy(revision => revision.MoveId))
        {
            var halves = group.ToArray();
            if (halves.Length != 2 || halves[0].Kind == halves[1].Kind) Fail();
        }
    }

    internal static TextDocument Edit(TextDocument document, Guid paragraphId, int start, int length,
        ImmutableArray<TextRun> runs, string author, DateTimeOffset time, Guid changeId, bool recordChange = true, bool mergeAdjacentRuns = false)
    {
        var paragraph = Find(document, paragraphId);
        if (runs.IsDefault || runs.Any(run => !IsTextRun(run)) || !TextComments.ValidRange(paragraph.Text, start, length) ||
            !IsAuthor(author) || changeId == Guid.Empty) Fail();
        if (runs.Any(run => run.Format.CharacterStyleId is not null))
            TextStyleResolver.ValidateCharacterAssignments(runs, document.Styles?.CharacterStyles.Select(style => style.Id).ToHashSet(StringComparer.Ordinal));
        var updated = Change(document, paragraph, start, length, runs, mergeAdjacentRuns: mergeAdjacentRuns);
        return ProjectEdit(document, updated, paragraph, Find(updated, paragraphId), start, start + length, start + RunText(runs).Length,
            recordChange ? author : null, time, changeId);
    }

    internal static TextDocument Move(TextDocument document, MoveTextWithRevision edit)
    {
        var source = Find(document, edit.SourceParagraphId);
        var target = Find(document, edit.DestinationParagraphId);
        if (edit.Length <= 0 || !TextComments.ValidRange(source.Text, edit.Start, edit.Length) ||
            !TextComments.ValidRange(target.Text, edit.Destination, 0) || !IsAuthor(edit.Author) || edit.MoveId == Guid.Empty ||
            edit.SourceParagraphId == edit.DestinationParagraphId && edit.Destination >= edit.Start && edit.Destination <= edit.Start + edit.Length) Fail();
        EnsureSafe(document, source, edit.Start, edit.Start + edit.Length);
        EnsureSafe(document, target, edit.Destination, edit.Destination);
        var moved = Slice(source.Runs, edit.Start, edit.Length);
        int destination = edit.SourceParagraphId == edit.DestinationParagraphId && edit.Destination > edit.Start
            ? edit.Destination - edit.Length : edit.Destination;
        var deleted = Change(document, source, edit.Start, edit.Length, []);
        deleted = TextParagraphBoundaries.Rebase(deleted, source.Id, edit.Start, edit.Start + edit.Length, edit.Start);
        var remaining = Shift(document.Revisions, source.Id, edit.Start, edit.Start + edit.Length, edit.Start);
        var origin = new TextRevision(edit.MoveId, TextRevisionKind.MoveFrom, source.Id, edit.Start, 0, edit.Author, edit.At, moved, edit.MoveId)
        {
            PartitionId = TextParagraphBoundaries.InlinePartition(document, source, edit.Start, edit.Start + edit.Length)
        };
        var withOrigin = deleted with { Revisions = AddRemoved(document.Revisions, remaining, origin, edit.Start + edit.Length) };
        var inserted = Change(withOrigin, Find(withOrigin, target.Id), destination, 0, moved);
        inserted = TextParagraphBoundaries.Rebase(inserted, target.Id, destination, destination, destination + edit.Length);
        remaining = Shift(withOrigin.Revisions, target.Id, destination, destination, destination + edit.Length);
        var result = inserted with { Revisions = remaining.Add(new(DerivedId(edit.MoveId), TextRevisionKind.MoveTo, target.Id,
            destination, edit.Length, edit.Author, edit.At, [], edit.MoveId)) };
        Validate(result);
        return result;
    }

    internal static TextDocument ApplyEquation(TextDocument document, TextParagraph paragraph, int at, int length,
        ImmutableArray<TextRun> replacement) => ApplyStructuredInline(document, paragraph, at, length, replacement, checkControlLocks: true);

    internal static TextDocument ApplyContentControl(TextDocument document, TextParagraph paragraph, int at, int length,
        ImmutableArray<TextRun> replacement) => ApplyStructuredInline(document, paragraph, at, length, replacement, checkControlLocks: false);

    private static TextDocument ApplyStructuredInline(TextDocument document, TextParagraph paragraph, int at, int length,
        ImmutableArray<TextRun> replacement, bool checkControlLocks)
    {
        if (!TextComments.ValidRange(paragraph.Text, at, length) || TextFields.Visible(paragraph.Fields)
            .Any(field => at > field.Start && at < field.Start + field.Length || length != 0 && at == field.Start && field.Length > 0))
            throw new InvalidDataException("请在域结果之外的有效段落位置编辑对象。");
        EnsureSafe(document, paragraph, at, at + length, protectStructure: false);
        var changed = Change(document, paragraph, at, length, replacement, checkControlLocks);
        return ProjectEdit(document, changed, paragraph, Find(changed, paragraph.Id), at, at + length,
            at + RunText(replacement).Length, null, null, Guid.Empty);
    }

    internal static TextDocument AfterProjection(TextDocument before, TextDocument after, string? author, DateTimeOffset? at)
    {
        bool tracking = before.TrackTextRevisions && author is not null;
        if (!tracking && before.Revisions.IsEmpty && !TextParagraphBoundaries.Present(before)) return after;
        var pending = before.Revisions.Select(item => item.ParagraphId).ToHashSet();
        pending.UnionWith(before.StructureRevisions.OfType<TextBoundaryRevision>().Select(item => item.ParagraphId));
        var next = TextComments.Paragraphs(after).ToDictionary(paragraph => paragraph.Id);
        var previous = TextComments.Paragraphs(before).ToDictionary(paragraph => paragraph.Id);
        if (pending.Any(id => !next.ContainsKey(id)))
            throw new InvalidOperationException("请先审阅该段落中的修订，再删除或合并段落。");
        if (tracking && (previous.Count != next.Count || previous.Keys.Any(id => !next.ContainsKey(id)) ||
            !before.Paragraphs.Select(item => item.Id).SequenceEqual(after.Paragraphs.Select(item => item.Id))))
            after = TextStructureRevisions.TrackRows(before, after, author!, at);

        var result = after;
        foreach (var (id, old) in previous)
        {
            if ((!tracking && !pending.Contains(id)) || !next.TryGetValue(id, out var current) || old.Runs.SequenceEqual(current.Runs)) continue;
            string beforeText = old.Text, currentText = current.Text;
            if (beforeText == currentText)
            {
                if (tracking) result = CaptureFormatting(result, old, current, author!, at, Guid.NewGuid());
                continue;
            }
            var (start, oldEnd, newEnd) = TextNavigation.ChangedRange(beforeText, currentText);
            if (TextComments.EarliestEquivalentEdit(beforeText, currentText, start, oldEnd, newEnd) < start &&
                (tracking || result.Revisions.Any(item => item.ParagraphId == id && item.Start <= oldEnd)))
                throw new InvalidOperationException("相同文字使修订位置不明确。请使用精确选区编辑或先审阅相关修订。");
            result = ProjectEdit(before with { Revisions = result.Revisions }, result, old, current, start, oldEnd, newEnd,
                tracking ? author : null, at, Guid.NewGuid());
        }
        Validate(result);
        return result;
    }

    internal static TextDocument Review(TextDocument document, ImmutableArray<Guid> ids, bool accept)
    {
        if (ids.IsDefault || ids.Length > Maximum) Fail();
        var requested = ids.ToHashSet();
        if (requested.Count == 0) return document;
        var selected = document.Revisions.Where(item => requested.Contains(item.Id)).ToArray();
        if (selected.Length != requested.Count) throw new EditConflictException("所选修订已发生变化，请刷新审阅列表。");
        var moves = selected.Where(item => item.MoveId.HasValue).Select(item => item.MoveId!.Value).ToHashSet();
        bool Selected(TextRevision item) => requested.Contains(item.Id) || item.MoveId is { } move && moves.Contains(move);
        if (accept) return document with { Revisions = document.Revisions.Where(item => !Selected(item)).ToImmutableArray() };

        var result = document;
        foreach (var item in document.Revisions.Reverse().Where(Selected).OrderByDescending(item => item.Start))
        {
            int index = DocumentValidation.IndexOf(result.Revisions, candidate => candidate.Id == item.Id);
            var latest = result.Revisions[index];
            var paragraph = Find(result, latest.ParagraphId);
            var replacement = latest.PreviousRuns;
            int newEnd = latest.Start + RunText(replacement).Length;
            result = Change(result, paragraph, latest.Start, latest.Length, replacement) with
            {
                Revisions = Shift(result.Revisions.RemoveAt(index), latest.ParagraphId, latest.Start, latest.Start + latest.Length,
                    newEnd, latest.Length == 0 ? index : -1)
            };
        }
        Validate(result);
        return result;
    }

    private static TextDocument ProjectEdit(TextDocument before, TextDocument after, TextParagraph old, TextParagraph current,
        int start, int oldEnd, int newEnd, string? author, DateTimeOffset? at, Guid id)
    {
        if (old.Text == current.Text) return author is null ? after : CaptureFormatting(after, old, current, author, at, id);
        Guid? partition = TextParagraphBoundaries.InlinePartition(before, old, start, oldEnd);
        var pendingInsertion = before.Revisions.FirstOrDefault(item => item.ParagraphId == old.Id && item.Kind == TextRevisionKind.Insertion &&
            item.Author == author && item.Start <= start && oldEnd <= item.Start + item.Length &&
            (start < oldEnd || start < item.Start + item.Length || (at - item.At)?.Duration() <= TimeSpan.FromSeconds(2)) &&
            TextParagraphBoundaries.InlinePartition(before, old, item.Start, item.Start + item.Length) == partition);
        EnsureSafe(before, old, start, oldEnd, pendingInsertion?.Id, author is not null);
        int delta = newEnd - oldEnd;
        var mapped = Shift(before.Revisions, old.Id, start, oldEnd, newEnd);
        if (pendingInsertion is not null)
        {
            int index = DocumentValidation.IndexOf(mapped, item => item.Id == pendingInsertion.Id);
            mapped = pendingInsertion.Length + delta == 0 ? mapped.RemoveAt(index) :
                mapped.SetItem(index, pendingInsertion with { Length = pendingInsertion.Length + delta, At = at });
        }
        else if (author is not null)
        {
            if (oldEnd > start) mapped = AddRemoved(before.Revisions, mapped, new(id, TextRevisionKind.Deletion, old.Id, start, 0, author, at,
                Slice(old.Runs, start, oldEnd - start)) { PartitionId = partition }, oldEnd);
            if (newEnd > start) mapped = mapped.Add(new(oldEnd == start ? id : DerivedId(id), TextRevisionKind.Insertion,
                old.Id, start, newEnd - start, author, at, []));
        }
        var result = TextParagraphBoundaries.Rebase(after with { Revisions = mapped }, old.Id, start, oldEnd, newEnd);
        Validate(result);
        return result;
    }

    private static TextDocument CaptureFormatting(TextDocument document, TextParagraph before, TextParagraph after,
        string author, DateTimeOffset? at, Guid id)
    {
        var old = before.Runs.Where(run => run.Text.Length != 0).ToArray();
        var current = after.Runs.Where(run => run.Text.Length != 0).ToArray();
        var revisions = document.Revisions;
        var existing = revisions.Where(item => item.ParagraphId == before.Id).ToArray();
        for (int i = 0, j = 0, left = 0, right = 0, start = 0; i < old.Length && j < current.Length;)
        {
            int length = Math.Min(old[i].Text.Length - left, current[j].Text.Length - right);
            if (old[i].Format != current[j].Format)
            {
                if (!existing.Any(item => item.Kind == TextRevisionKind.Insertion && item.Author == author &&
                        item.Start <= start && start + length <= item.Start + item.Length))
                {
                    EnsureSafe(document, before, start, start + length, protectStructure: false);
                    revisions = revisions.Add(new(revisions == document.Revisions ? id : Guid.NewGuid(), TextRevisionKind.Formatting,
                        before.Id, start, length, author, at, [old[i] with { Text = old[i].Text.Substring(left, length) }]));
                }
            }
            start += length; left += length; right += length;
            if (left == old[i].Text.Length) { i++; left = 0; }
            if (right == current[j].Text.Length) { j++; right = 0; }
        }
        var result = document with { Revisions = revisions };
        Validate(result);
        return result;
    }

    internal static void EnsureSafe(TextDocument document, TextParagraph paragraph, int start, int end, Guid? except = null,
        bool protectStructure = true)
    {
        bool Overlaps(int at, int length) => at < end && start < at + length;
        _ = TextParagraphBoundaries.InlinePartition(document, paragraph, start, end);
        if (document.Revisions.Any(item => item.ParagraphId == paragraph.Id && item.Id != except &&
                (item.Length == 0 ? start < item.Start && item.Start < end : Overlaps(item.Start, item.Length))))
            throw new InvalidOperationException("请先审阅与选区重叠的修订。");
        if (!protectStructure) return;
        if (TextFields.Visible(paragraph.Fields).Any(item => Overlaps(item.Start, item.Length)))
            throw new InvalidOperationException("请在域内容之外进行追踪编辑。");
        if (start == end) return;
        if (paragraph.Links.Any(item => Overlaps(item.Start, item.Length)) || paragraph.Bookmarks.Any(item => Overlaps(item.Start, item.Length)) ||
            HasComment() ||
            document.Notes.Any(note => note.ParagraphId == paragraph.Id && note.Offset >= start && note.Offset < end) ||
            TextNavigation.Segments(paragraph).Any(item => (item.Run.Picture is not null || item.Run.Equation is not null || item.Run.ContentControl is not null) && start <= item.Offset && item.Offset < end))
            throw new InvalidOperationException("追踪删除或移动时，请使用不含图片、公式、内容控件、域、链接、书签、批注或注释锚点的选区。");

        bool HasComment()
        {
            if (document.CommentThreads.IsEmpty) return false;
            var story = new TextCommentStory(document);
            return document.CommentThreads.Any(item => story.Segment(item.Anchor, paragraph.Id) is { } segment &&
                Overlaps(segment.Start, segment.Length));
        }
    }

    private static ImmutableArray<TextRevision> Shift(ImmutableArray<TextRevision> revisions, Guid paragraphId,
        int start, int oldEnd, int newEnd, int zeroOrder = -1)
    {
        int delta = newEnd - oldEnd;
        if (delta == 0) return revisions;
        return revisions.Select((item, index) => item.ParagraphId == paragraphId &&
            (item.Start >= oldEnd && (item.Length > 0 || item.Start != start || zeroOrder >= 0 && index >= zeroOrder))
            ? item with { Start = item.Start + delta } : item).ToImmutableArray();
    }

    private static ImmutableArray<TextRevision> AddRemoved(ImmutableArray<TextRevision> before, ImmutableArray<TextRevision> after,
        TextRevision removed, int oldEnd)
    {
        for (int i = 0; i < before.Length; i++)
            if (before[i] is { Length: 0 } next && next.ParagraphId == removed.ParagraphId && next.Start == oldEnd)
                return after.Insert(i, removed);
        return after.Add(removed);
    }

    private static TextParagraph Find(TextDocument document, Guid id) => TextComments.Paragraphs(document).FirstOrDefault(item => item.Id == id) ??
        throw new InvalidDataException("修订的段落已不存在。");

    private static TextDocument Change(TextDocument document, TextParagraph paragraph, int start, int length, ImmutableArray<TextRun> replacement,
        bool checkControlLocks = true, bool mergeAdjacentRuns = false)
    {
        if (length == 0 && replacement.IsEmpty) return document;
        int end = start + length;
        var pieces = Partition(paragraph.Runs, start, end);
        var runs = pieces.Before.AddRange(replacement).AddRange(pieces.After);
        int newLength = RunText(replacement).Length;
        var normal = runs.IsEmpty ? [new TextRun("")] : mergeAdjacentRuns ? TextNavigation.JoinPlainRuns(runs) : runs;
        bool sameText = length == newLength && paragraph.Text.AsSpan(start, length).SequenceEqual(RunText(replacement));
        var changed = sameText
            ? paragraph with { Runs = normal }
            : TextNavigation.ReplaceRunsAt(paragraph, normal, start, end, newLength, preserveFields: true);
        var body = document.Paragraphs.IndexOf(paragraph);
        TextDocument result = body >= 0 ? document with { Paragraphs = document.Paragraphs.SetItem(body, changed) } : document with
        {
            Tables = document.Tables.Select(table => table with { Rows = table.Rows.Select(row => row with
            {
                Cells = row.Cells.Select(cell => cell.Paragraphs.Contains(paragraph) ? cell with
                    { Paragraphs = cell.Paragraphs.Replace(paragraph, changed) } : cell).ToImmutableArray()
            }).ToImmutableArray() }).ToImmutableArray()
        };
        result = TextComments.Remap(document, result, (paragraph.Id, start, end, start + newLength));
        result = TextNotes.Remap(document, result, (paragraph.Id, start, end, start + newLength));
        if (!sameText) result = TextNavigation.RemapBookmarkEdit(document, result, paragraph.Id, start, length, newLength);
        DocumentValidation.TextBody(result.Paragraphs, result.Tables, result.Assets, result.PagePictures);
        if (checkControlLocks) TextContentControls.CheckLocks(document, result.Paragraphs, result.Tables);
        TextComments.Validate(result);
        return result;
    }

    internal static ImmutableArray<TextRun> Slice(ImmutableArray<TextRun> runs, int start, int length) => Partition(runs, start, start + length).Inside;

    internal static (ImmutableArray<TextRun> Before, ImmutableArray<TextRun> Inside, ImmutableArray<TextRun> After) Partition(
        ImmutableArray<TextRun> runs, int start, int end)
    {
        var before = ImmutableArray.CreateBuilder<TextRun>();
        var inside = ImmutableArray.CreateBuilder<TextRun>();
        var after = ImmutableArray.CreateBuilder<TextRun>();
        int at = 0;
        foreach (var run in runs)
        {
            int next = at + run.Text.Length;
            if (run.Picture is not null) (at < start ? before : after).Add(run);
            AddPiece(before, at, Math.Min(next, start));
            AddPiece(inside, Math.Max(at, start), Math.Min(next, end));
            AddPiece(after, Math.Max(at, end), next);

            void AddPiece(ImmutableArray<TextRun>.Builder destination, int from, int to)
            {
                if (from < to) destination.Add(run with { Text = run.Text[(from - at)..(to - at)] });
            }
            at = next;
        }
        return (before.ToImmutable(), inside.ToImmutable(), after.ToImmutable());
    }

    internal static string RunText(ImmutableArray<TextRun> runs) => string.Concat(runs.Select(run => run.Text));

    internal static bool IsAuthor(string? value) => value is { Length: >= 1 and <= 255 } && !string.IsNullOrWhiteSpace(value) &&
        !value.Any(char.IsControl) && XmlString(value);

    private static bool IsTextRun(TextRun? run) => run is { Picture: null, Equation: null, ContentControl: null, Text: not null, Format: not null } &&
        XmlString(run.Text.Replace(TextColumnLayout.Break, '\n').Replace(TextParagraphPagination.PageBreak, '\n')) &&
        (run.Format.PointSize is null || run.Format.PointSize is >= 1 and <= 400) &&
        TextCharacterEffects.Valid(run.Format.Highlight, run.Format.CharacterSpacing, run.Format.Baseline, run.Format.Emphasis);

    private static bool XmlString(string text)
    {
        try { XmlConvert.VerifyXmlChars(text); return true; }
        catch (XmlException) { return false; }
    }

    private static Guid DerivedId(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        bytes[15] ^= 0x80;
        return new Guid(bytes);
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Fail() => throw new InvalidDataException("文字修订的段落范围、作者或内容无效，或已超出容量。");
}
