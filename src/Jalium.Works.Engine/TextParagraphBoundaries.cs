using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>An inserted paragraph mark between two visible paragraphs, or a removed mark at a UTF-16 offset in the joined paragraph.</summary>
public sealed record TextParagraphBoundaryRevision(Guid Id, string Author, DateTimeOffset? At, Guid ParagraphId,
    Guid? FollowingParagraphId = null, int? RemovedOffset = null, TextParagraph? RemovedParagraph = null)
    : TextStructureRevision(Id, Author, At)
{
    [JsonIgnore]
    public bool IsDeletion => RemovedParagraph is not null;
}

/// <summary>Splits a paragraph under revision tracking. The new prefix receives PrefixId and the suffix retains ParagraphId.</summary>
public sealed record InsertTextParagraphBoundary(Guid ParagraphId, int Offset, Guid PrefixId, string Author, DateTimeOffset At, Guid RevisionId)
    : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId, PrefixId];

    internal override OfficeDocument Apply(OfficeDocument document) =>
        TextParagraphBoundaries.Insert(document, this);
}

/// <summary>Tracks deletion of the mark between two adjacent paragraphs in one story.</summary>
public sealed record DeleteTextParagraphBoundary(Guid ParagraphId, Guid FollowingParagraphId, string Author, DateTimeOffset At,
    Guid RevisionId, bool KeepLeadingFormat = true) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId, FollowingParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document) =>
        TextParagraphBoundaries.Delete(document, this);
}

internal readonly record struct PhysicalParagraphMark(Guid Id, string Author, DateTimeOffset? At, Guid ParagraphId,
    bool Removed, bool Pending = true);

internal static class TextParagraphBoundaries
{
    internal static bool Present(TextDocument document) =>
        document.StructureRevisions.Any(item => item is TextParagraphBoundaryRevision);

    internal static TextDocument Insert(OfficeDocument document, InsertTextParagraphBoundary edit)
    {
        var text = RequireTracking(document, edit.Author, edit.RevisionId);
        if (edit.PrefixId == Guid.Empty) throw Invalid();
        var target = TextComments.Paragraphs(text).FirstOrDefault(item => item.Id == edit.ParagraphId)
            ?? throw new EditConflictException("要拆分的段落已移除。");
        if (!TextComments.ValidRange(target.Text, edit.Offset, 0)) throw Invalid();
        var cuts = Cuts(text, target.Id);
        var at = cuts.Length == 0 ? new TextRangePoint(target.Id, edit.Offset) :
            TextParagraphBoundaryProjection.Place(new(target.Id, edit.Offset),
                TextParagraphBoundaryProjection.Extents(target.Id, target.Text.Length, cuts), end: false);
        var physical = TextParagraphBoundaryProjection.Expand(text, out var marks);
        var updated = TextParagraphBoundaryProjection.InsertSplit(physical, at.ParagraphId, at.Offset, edit.PrefixId);
        return TextParagraphBoundaryProjection.Collapse(updated, marks.Add(new(edit.RevisionId, edit.Author, edit.At, edit.PrefixId, Removed: false)));
    }

    internal static TextDocument Delete(OfficeDocument document, DeleteTextParagraphBoundary edit)
    {
        var text = RequireTracking(document, edit.Author, edit.RevisionId);
        var paragraphs = TextComments.Paragraphs(text).ToDictionary(item => item.Id);
        if (!paragraphs.TryGetValue(edit.ParagraphId, out var left) || !paragraphs.TryGetValue(edit.FollowingParagraphId, out var right) ||
            Following(text, left.Id)?.Id != right.Id) throw new EditConflictException("要合并的段落已移除或不再相邻。");
        var physical = TextParagraphBoundaryProjection.Expand(text, out var marks);
        var inserted = marks.FirstOrDefault(item => item.ParagraphId == left.Id);
        if (inserted.Id != Guid.Empty)
        {
            if (inserted.Removed || inserted.Author != edit.Author) throw TextParagraphBoundaryProjection.CannotChange();
            return TextParagraphBoundaryProjection.Collapse(physical, marks.Replace(inserted, inserted with { Removed = true, Pending = false }));
        }
        if (edit.KeepLeadingFormat && left.Text.Length != 0)
        {
            var properties = TextStructureRevisions.Properties(left) with { Id = right.Id };
            if (!TextStructureRevisions.SameProperties(properties, right))
            {
                var oldTail = TextComments.Paragraphs(physical).First(item => item.Id == right.Id);
                var styled = TextNavigation.RewriteParagraphs(physical, item => item.Id == right.Id
                    ? TextStructureRevisions.RestoreProperties(item, properties) : item);
                physical = TextStructureRevisions.TrackFormat(physical, styled, oldTail, edit.Author, edit.At);
            }
        }
        return TextParagraphBoundaryProjection.Collapse(physical, marks.Add(new(edit.RevisionId, edit.Author, edit.At, left.Id, Removed: true)));
    }

    internal static TextDocument Review(TextDocument document, HashSet<Guid> requested, bool accept)
    {
        var physical = TextParagraphBoundaryProjection.Expand(document, out var marks);
        var inlines = physical.Revisions.Where(item => requested.Contains(item.Id)).Select(item => item.Id).ToImmutableArray();
        var reviewed = TextRevisions.Review(physical, inlines, accept);
        if (reviewed.Paragraphs != physical.Paragraphs || reviewed.Tables != physical.Tables)
        {
            reviewed = TextFieldSpans.Remap(physical, reviewed);
            reviewed = TextEditingProtectionPolicy.AfterEdit(physical, reviewed, new ReviewTextRevisions(inlines, accept));
        }
        reviewed = TextStructureRevisions.Review(reviewed, requested, accept);
        var remaining = marks.Where(item => !requested.Contains(item.Id) || item.Removed == accept)
            .Select(item => requested.Contains(item.Id) ? item with { Removed = true, Pending = false } : item);
        return TextParagraphBoundaryProjection.Collapse(reviewed, remaining);
    }

    internal static TextParagraph? Following(TextDocument document, Guid id)
    {
        foreach (var story in Stories(document))
        {
            int index = DocumentValidation.FindIndex(story, item => item.Id == id);
            if (index >= 0) return index + 1 < story.Length ? story[index + 1] : null;
        }
        return null;
    }

    internal static IEnumerable<ImmutableArray<TextParagraph>> Stories(TextDocument document)
    {
        yield return document.Paragraphs;
        foreach (var table in document.Tables)
        foreach (var row in table.Rows)
        foreach (var cell in row.Cells)
            yield return cell.Paragraphs;
    }

    internal static (Guid ParagraphId, int Offset)? Anchor(TextDocument document, TextParagraphBoundaryRevision mark) =>
        mark.RemovedOffset is { } offset ? (mark.ParagraphId, offset) :
            TextComments.Paragraphs(document).FirstOrDefault(item => item.Id == mark.ParagraphId) is { } paragraph
                ? (paragraph.Id, paragraph.Text.Length) : null;

    internal static (Guid ParagraphId, int Offset)? ParagraphPosition(TextDocument document, Guid id)
    {
        foreach (var entry in ArchivedPositions(document))
            if (entry.Key == id) return entry.Value;
        return TextComments.Paragraphs(document).Any(item => item.Id == id) ? (id, 0) : null;
    }

    internal static IEnumerable<KeyValuePair<Guid, (Guid ParagraphId, int Offset)>> ArchivedPositions(TextDocument document)
    {
        foreach (var group in document.StructureRevisions.OfType<TextParagraphBoundaryRevision>()
            .Where(item => item.IsDeletion).GroupBy(item => item.ParagraphId))
        {
            int start = 0;
            foreach (var mark in TextParagraphBoundaryProjection.Ordered(group))
            {
                yield return KeyValuePair.Create(mark.RemovedParagraph!.Id, (group.Key, start));
                start = mark.RemovedOffset!.Value;
            }
        }
    }

    internal static Guid? InlinePartition(TextDocument document, TextParagraph paragraph, int start, int end)
    {
        var cuts = Cuts(document, paragraph.Id);
        if (cuts.Length == 0) return null;
        if (cuts.Any(item => start < item.RemovedOffset && item.RemovedOffset < end)) throw TextParagraphBoundaryProjection.CannotChange();
        var at = TextParagraphBoundaryProjection.Place(new(paragraph.Id, start),
            TextParagraphBoundaryProjection.Extents(paragraph.Id, paragraph.Text.Length, cuts), end: false);
        return at.ParagraphId == paragraph.Id ? null : at.ParagraphId;
    }

    internal static TextDocument Rebase(TextDocument document, Guid paragraph, int start, int end, int newEnd)
    {
        int delta = newEnd - end;
        if (delta == 0 || document.StructureRevisions.IsEmpty) return document;
        var marks = document.StructureRevisions;
        ImmutableArray<TextStructureRevision>.Builder? result = null;
        for (int index = 0; index < marks.Length; index++)
        {
            if (marks[index] is not TextParagraphBoundaryRevision mark || mark.ParagraphId != paragraph ||
                mark.RemovedOffset is not { } cut || cut <= start) continue;
            if (cut < end) throw TextParagraphBoundaryProjection.CannotChange();
            result ??= marks.ToBuilder();
            result[index] = mark with { RemovedOffset = cut + delta };
        }
        return result is null ? document : document with { StructureRevisions = result.ToImmutable() };
    }

    internal static TextDocument ValidatedPhysicalDocument(TextDocument document)
    {
        var marks = document.StructureRevisions.OfType<TextParagraphBoundaryRevision>().ToArray();
        if (marks.Length == 0)
        {
            if (document.Revisions.Any(item => item.PartitionId.HasValue)) throw Invalid();
            return document;
        }
        var paragraphs = TextComments.Paragraphs(document).ToDictionary(item => item.Id);
        var idOwners = paragraphs.Keys.ToHashSet();
        var boundaries = new HashSet<Guid>();
        var next = Stories(document).SelectMany(story => story.Zip(story.Skip(1), (first, second) => (first.Id, second)))
            .ToDictionary(item => item.Id, item => item.second.Id);
        var stopped = document.Tables.Select(table => table.AfterParagraphId)
            .Concat(document.SectionBreaks.Select(section => (Guid?)section.AfterParagraphId)).ToHashSet();
        foreach (var mark in marks)
        {
            if (!paragraphs.TryGetValue(mark.ParagraphId, out var paragraph)) throw Invalid();
            if (mark.RemovedParagraph is { } prefix)
            {
                if (prefix.Id == Guid.Empty || !idOwners.Add(prefix.Id) ||
                    prefix != TextParagraphBoundaryProjection.BoundaryProperties(prefix) || mark.FollowingParagraphId is not null ||
                    mark.RemovedOffset is not { } offset || !TextComments.ValidRange(paragraph.Text, offset, 0))
                    throw Invalid();
            }
            else if (mark.RemovedOffset is not null || !boundaries.Add(mark.ParagraphId) || stopped.Contains(mark.ParagraphId) ||
                mark.FollowingParagraphId is not { } following || !next.TryGetValue(mark.ParagraphId, out Guid actual) || following != actual)
                throw Invalid();
        }
        var partitions = marks.Where(item => item.RemovedParagraph is not null).ToDictionary(item => item.RemovedParagraph!.Id, item => item.ParagraphId);
        if (document.Revisions.Any(item => item.PartitionId is { } partition && (item.Length != 0 ||
            !partitions.TryGetValue(partition, out Guid owner) || owner != item.ParagraphId))) throw Invalid();
        return TextParagraphBoundaryProjection.Expand(document, out _);
    }

    private static TextParagraphBoundaryRevision[] Cuts(TextDocument document, Guid paragraph) =>
        TextParagraphBoundaryProjection.Ordered(document.StructureRevisions.OfType<TextParagraphBoundaryRevision>()
            .Where(item => item.ParagraphId == paragraph && item.RemovedParagraph is not null));

    private static TextDocument RequireTracking(OfficeDocument document, string author, Guid revision)
    {
        if (document is not TextDocument { TrackTextRevisions: true } text)
            throw new InvalidOperationException("当前文档没有开启修订记录。");
        if (revision == Guid.Empty || !TextRevisions.IsAuthor(author) || text.Revisions.Any(item => item.Id == revision) ||
            text.StructureRevisions.Length >= TextRevisions.Maximum || text.StructureRevisions.Any(item => item.Id == revision)) throw Invalid();
        return text;
    }

    private static InvalidDataException Invalid() => new("段落标记修订无效。");
}
