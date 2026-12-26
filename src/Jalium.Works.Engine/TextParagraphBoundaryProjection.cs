using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static class TextParagraphBoundaryProjection
{
    internal readonly record struct Segment(Guid ParagraphId, int Start, int End);
    private readonly record struct Destination(Guid ParagraphId, int Offset, Guid Ending);

    internal static TextDocument Collapse(TextDocument document, IEnumerable<PhysicalParagraphMark> marks, Action? unsupported = null)
    {
        var all = marks.ToArray();
        if (all.Length == 0) return document;
        var figures = document.Figures.Select(item => item.AnchorParagraphId).ToHashSet();
        var tablesAfter = document.Tables.Where(item => item.AfterParagraphId.HasValue)
            .Select(item => item.AfterParagraphId!.Value).ToHashSet();
        if (unsupported is not null && all.Any(IsSectionJoin))
        {
            // A compound mark is indivisible. Keep the separator if its paragraphs cannot join.
            var eligible = document.Paragraphs.Zip(document.Paragraphs.Skip(1))
                .Where(pair => !figures.Contains(pair.First.Id) && !tablesAfter.Contains(pair.First.Id) &&
                    !HasBlockContents(pair.First) && !HasBlockContents(pair.Second))
                .Select(pair => pair.First.Id).ToHashSet();
            var supported = all.Where(mark => !IsSectionJoin(mark) || eligible.Contains(mark.ParagraphId)).ToArray();
            if (supported.Length != all.Length) unsupported();
            if (supported.Length == 0) return document;
            all = supported;
        }
        document = TextSectionBreakRevisions.Collapse(document, all, out var archivedSections);
        var byParagraph = all.Where(item => item.HasParagraph).ToDictionary(item => item.ParagraphId);
        var logicalSections = all.Where(item => !item.HasParagraph && item.Pending).ToDictionary(item => item.ParagraphId);
        var result = document.StructureRevisions.ToBuilder();
        foreach (var mark in logicalSections.Values)
            result.Add(Create(mark, mark.ParagraphId));
        var destinations = new Dictionary<Guid, Destination>();
        var removedProperties = new HashSet<Guid>();
        var sectionEnds = document.SectionBreaks.Select(item => item.AfterParagraphId).ToHashSet();
        var projected = RewriteStories(document, Story);
        if (byParagraph.Count != 0) unsupported?.Invoke();
        for (int index = result.Count - 1; index >= 0; index--)
        {
            if (result[index] is TextParagraphFormatRevision format && removedProperties.Contains(format.ParagraphId))
                result.RemoveAt(index);
            else if (result[index] is TextBoundaryRevision { FollowingParagraphId: { } following } boundary &&
                destinations.TryGetValue(following, out var next))
                result[index] = boundary with { FollowingParagraphId = next.ParagraphId };
        }
        var view = destinations.Count == 0 ? projected : RewriteAnchors(document, projected, Point, Revision);
        view = view with { StructureRevisions = result.ToImmutable() };
        return all.Any(item => item.HasSection) ? TextPictures.Prune(view) : view;

        static bool IsSectionJoin(PhysicalParagraphMark mark) => mark is { Kind: TextBoundaryKind.SectionAndParagraph, Removed: true };

        TextBoundaryRevision Create(PhysicalParagraphMark mark, Guid owner, Guid? following = null, int? cut = null, TextParagraph? prefix = null) =>
            mark.HasSection
                ? new TextSectionBreakRevision(mark.Id, mark.Author, mark.At, owner,
                    archivedSections.GetValueOrDefault(mark.ParagraphId), following, cut, prefix) { AdoptFollowingStart = mark.AdoptFollowingStart }
                : new TextParagraphBoundaryRevision(mark.Id, mark.Author, mark.At, owner, following, cut, prefix);

        ImmutableArray<TextParagraph> Story(ImmutableArray<TextParagraph> paragraphs)
        {
            if (!paragraphs.Any(item => byParagraph.ContainsKey(item.Id))) return paragraphs;
            var content = ImmutableArray.CreateBuilder<TextParagraph>();
            for (int first = 0; first < paragraphs.Length;)
            {
                int last = first;
                while (last + 1 < paragraphs.Length && byParagraph.TryGetValue(paragraphs[last].Id, out var mark) && mark.Removed)
                {
                    var left = paragraphs[last];
                    if (sectionEnds.Contains(left.Id) || logicalSections.ContainsKey(left.Id) || figures.Contains(left.Id) || tablesAfter.Contains(left.Id) ||
                        HasBlockContents(left) || HasBlockContents(paragraphs[last + 1]))
                    {
                        if (unsupported is null) throw CannotChange();
                        break;
                    }
                    last++;
                }
                var tail = paragraphs[last];
                content.Add(first == last ? tail : Combine(paragraphs.AsSpan(first, last - first + 1), tail));
                if (byParagraph.Remove(tail.Id, out var remaining))
                {
                    if (!remaining.Removed && remaining.Pending && last + 1 < paragraphs.Length && !tablesAfter.Contains(tail.Id) &&
                        (remaining.HasSection || !sectionEnds.Contains(tail.Id) || logicalSections.ContainsKey(tail.Id)))
                        result.Add(Create(remaining, tail.Id, following: paragraphs[last + 1].Id));
                    else if (remaining.Pending) unsupported?.Invoke();
                }
                first = last + 1;
            }
            return content.ToImmutable();
        }

        TextParagraph Combine(ReadOnlySpan<TextParagraph> paragraphs, TextParagraph tail)
        {
            var runs = ImmutableArray.CreateBuilder<TextRun>();
            var links = ImmutableArray.CreateBuilder<ParagraphLink>();
            var fields = ImmutableArray.CreateBuilder<TextField>();
            var guides = ImmutableArray.CreateBuilder<TextPhoneticGuide>();
            var archived = new List<TextBoundaryRevision>();
            int length = paragraphs.SumLengths();
            Guid ending = tail.Id;
            for (int index = paragraphs.Length - 1; index >= 0; index--)
            {
                var paragraph = paragraphs[index];
                int count = paragraph.Text.Length;
                if (index != paragraphs.Length - 1 && byParagraph.Remove(paragraph.Id, out var removed))
                {
                    if (removed.Pending)
                    {
                        ending = paragraph.Id;
                        archived.Add(Create(removed, tail.Id, cut: length, prefix: BoundaryProperties(paragraph)));
                    }
                    else removedProperties.Add(paragraph.Id);
                }
                length -= count;
                destinations.Add(paragraph.Id, new(tail.Id, length, ending));
            }
            for (int index = archived.Count - 1; index >= 0; index--) result.Add(archived[index]);
            for (int index = 0; index < paragraphs.Length; index++)
            {
                var paragraph = paragraphs[index];
                int offset = destinations[paragraph.Id].Offset;
                runs.AddRange(paragraph.Runs.Where(run => run.Text.Length != 0 || run.Picture is not null));
                links.AddRange(paragraph.Links.Select(link => link with { Start = link.Start + offset }));
                fields.AddRange(paragraph.Fields.Select(field => field with { Start = field.Start + offset }));
                guides.AddRange(paragraph.PhoneticGuides.Select(guide => guide with { Start = guide.Start + offset }));
            }
            return tail with
            {
                Runs = NonEmpty(runs.ToImmutable()),
                Links = links.ToImmutable(),
                Fields = fields.ToImmutable(),
                PhoneticGuides = guides.ToImmutable(),
                Bookmarks = []
            };
        }

        TextRangePoint Point(TextRangePoint point, bool _) => destinations.TryGetValue(point.ParagraphId, out var mapped)
            ? new(mapped.ParagraphId, point.Offset + mapped.Offset) : point;

        TextRevision Revision(TextRevision item) => destinations.TryGetValue(item.ParagraphId, out var mapped)
            ? item with
            {
                ParagraphId = mapped.ParagraphId,
                Start = item.Start + mapped.Offset,
                PartitionId = item.Length == 0 && mapped.Ending != mapped.ParagraphId ? mapped.Ending : null
            } : item;
    }

    internal static TextDocument Expand(TextDocument document, out ImmutableArray<PhysicalParagraphMark> marks)
    {
        var boundaries = document.StructureRevisions.OfType<TextBoundaryRevision>().ToArray();
        if (boundaries.Length == 0)
        {
            marks = [];
            return document;
        }
        var byParagraph = boundaries.Where(item => item.RemovedParagraph is not null).ToLookup(item => item.ParagraphId);
        var physical = ImmutableArray.CreateBuilder<PhysicalParagraphMark>(boundaries.Length);
        foreach (var mark in boundaries)
            physical.Add(new(mark.Id, mark.Author, mark.At, mark.PhysicalEnd, mark.IsDeletion, Kind: mark.Kind,
                AdoptFollowingStart: mark is TextSectionBreakRevision { AdoptFollowingStart: true }));
        var segments = new Dictionary<Guid, ImmutableArray<Segment>>();
        var projected = RewriteStories(document, Story);
        marks = physical.MoveToImmutable();
        var view = segments.Count == 0 ? projected : RewriteAnchors(document, projected, Point, Revision);
        view = view with { StructureRevisions = [.. document.StructureRevisions.Where(item => item is not TextBoundaryRevision)] };
        return TextSectionBreakRevisions.Expand(document, view, boundaries.OfType<TextSectionBreakRevision>());

        ImmutableArray<TextParagraph> Story(ImmutableArray<TextParagraph> paragraphs)
        {
            if (!paragraphs.Any(item => byParagraph.Contains(item.Id))) return paragraphs;
            var result = ImmutableArray.CreateBuilder<TextParagraph>();
            foreach (var paragraph in paragraphs)
            {
                if (!byParagraph.Contains(paragraph.Id)) { result.Add(paragraph); continue; }
                var cuts = Ordered(byParagraph[paragraph.Id]);
                var parts = cuts.Select(item => item.RemovedParagraph!).Append(paragraph).ToArray();
                var extent = Extents(paragraph.Id, paragraph.Text.Length, cuts);
                segments.Add(paragraph.Id, extent);
                result.AddRange(Separate(paragraph, parts, extent));
            }
            return result.ToImmutable();
        }

        TextRangePoint Point(TextRangePoint point, bool end) =>
            segments.TryGetValue(point.ParagraphId, out var extent) ? Place(point, extent, end) : point;

        TextRevision Revision(TextRevision item)
        {
            if (!segments.TryGetValue(item.ParagraphId, out var extent)) return item;
            var start = Place(new(item.ParagraphId, item.Start), extent, end: false, item.PartitionId);
            if (item.Length > 0 && Place(new(item.ParagraphId, item.Start + item.Length), extent, end: true).ParagraphId != start.ParagraphId)
                throw CannotChange();
            return item with { ParagraphId = start.ParagraphId, Start = start.Offset, PartitionId = null };
        }
    }

    internal static TextDocument InsertSplit(TextDocument document, Guid id, int offset, Guid prefixId)
    {
        var paragraph = TextComments.Paragraphs(document).FirstOrDefault(item => item.Id == id) ??
            throw new EditConflictException("要拆分的段落已移除。");
        if (HasBlockContents(paragraph) || !TextComments.ValidRange(paragraph.Text, offset, 0) ||
            TextComments.Paragraphs(document).Any(item => item.Id == prefixId)) throw CannotChange();
        ImmutableArray<Segment> segments = [new(prefixId, 0, offset), new(id, offset, paragraph.Text.Length)];
        var prefix = BoundaryProperties(paragraph) with { Id = prefixId, NativeParagraphId = null };
        var halves = Separate(paragraph, [prefix, paragraph], segments);
        var updated = RewriteStories(document, items =>
        {
            int index = items.IndexOf(paragraph);
            return index < 0 ? items : items.RemoveAt(index).InsertRange(index, halves);
        });
        return RewriteAnchors(document, updated, (point, end) => point.ParagraphId == id ? Place(point, segments, end) : point,
            item =>
            {
                if (item.ParagraphId != id) return item;
                if (item.Start < offset && item.Start + item.Length > offset) throw CannotChange();
                var start = Place(new(id, item.Start), segments, end: false);
                return item with { ParagraphId = start.ParagraphId, Start = start.Offset };
            });
    }

    internal static TextBoundaryRevision[] Ordered(IEnumerable<TextBoundaryRevision> marks) =>
        [.. marks.OrderBy(item => item.RemovedOffset)];

    internal static ImmutableArray<Segment> Extents(Guid paragraph, int length, TextBoundaryRevision[] ordered)
    {
        var result = ImmutableArray.CreateBuilder<Segment>(ordered.Length + 1);
        int start = 0;
        foreach (var mark in ordered)
        {
            int end = mark.RemovedOffset!.Value;
            result.Add(new(mark.RemovedParagraph!.Id, start, end));
            start = end;
        }
        result.Add(new(paragraph, start, length));
        return result.MoveToImmutable();
    }

    internal static TextRangePoint Place(TextRangePoint point, ImmutableArray<Segment> segments, bool end, Guid? affinity = null)
    {
        if (affinity is { } preferred)
            foreach (var segment in segments)
                if (segment.ParagraphId == preferred && point.Offset >= segment.Start && point.Offset <= segment.End)
                    return new(segment.ParagraphId, point.Offset - segment.Start);
        foreach (var segment in segments)
            if (point.Offset < segment.End || end && point.Offset == segment.End && segment.End > segment.Start)
                return new(segment.ParagraphId, point.Offset - segment.Start);
        var last = segments[^1];
        return new(last.ParagraphId, point.Offset - last.Start);
    }

    internal static TextParagraph BoundaryProperties(TextParagraph paragraph) =>
        TextStructureRevisions.Properties(paragraph) with { NativeParagraphId = paragraph.NativeParagraphId };

    private static ImmutableArray<TextParagraph> Separate(TextParagraph paragraph, TextParagraph[] formats, ImmutableArray<Segment> segments)
    {
        var runs = segments.Select(_ => ImmutableArray.CreateBuilder<TextRun>()).ToArray();
        int position = 0, current = 0;
        foreach (var run in paragraph.Runs)
        {
            while (current < segments.Length - 1 && position == segments[current].End) current++;
            if (run.Text.Length == 0)
            {
                if (run.Picture is not null) runs[current].Add(run);
                continue;
            }
            int consumed = 0;
            while (consumed < run.Text.Length)
            {
                int count = Math.Min(run.Text.Length - consumed, segments[current].End - position);
                if (count != 0) runs[current].Add(count == run.Text.Length ? run : run with { Text = run.Text.Substring(consumed, count) });
                consumed += count;
                position += count;
                if (consumed < run.Text.Length) current++;
            }
        }
        var result = ImmutableArray.CreateBuilder<TextParagraph>(segments.Length);
        var fieldOwners = paragraph.Fields.ToLookup(field =>
        {
            var start = Place(new(paragraph.Id, field.Start), segments, end: false);
            if (field.Length > 0 && Place(new(paragraph.Id, field.Start + field.Length), segments, end: true).ParagraphId != start.ParagraphId)
                throw CannotChange();
            return start.ParagraphId;
        });
        for (int index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            result.Add(formats[index] with
            {
                Runs = NonEmpty(runs[index].ToImmutable()),
                Links = [.. paragraph.Links.Where(link => link.Start < segment.End && segment.Start < link.Start + link.Length)
                    .Select(link =>
                    {
                        int start = Math.Max(link.Start, segment.Start);
                        return link with
                        {
                            Id = start == link.Start ? link.Id : StableIds.From(link.Id.ToString("N"), segment.ParagraphId.ToString("N")),
                            Start = start - segment.Start,
                            Length = Math.Min(segment.End, link.Start + link.Length) - start
                        };
                    })],
                Fields = [.. fieldOwners[segment.ParagraphId].Select(field => field with { Start = field.Start - segment.Start })],
                PhoneticGuides = TextPhoneticGuides.Slice(paragraph, segment.Start, segment.End),
                Bookmarks = []
            });
        }
        return result.MoveToImmutable();
    }

    private static TextDocument RewriteStories(TextDocument document, Func<ImmutableArray<TextParagraph>, ImmutableArray<TextParagraph>> rewrite)
    {
        var body = rewrite(document.Paragraphs);
        var tables = document.Tables;
        for (int tableIndex = 0; tableIndex < tables.Length; tableIndex++)
        {
            var table = tables[tableIndex];
            var rows = table.Rows;
            for (int rowIndex = 0; rowIndex < rows.Length; rowIndex++)
            {
                var row = rows[rowIndex];
                var cells = row.Cells;
                for (int cellIndex = 0; cellIndex < cells.Length; cellIndex++)
                {
                    var cell = cells[cellIndex];
                    var paragraphs = rewrite(cell.Paragraphs);
                    if (paragraphs != cell.Paragraphs) cells = cells.SetItem(cellIndex, cell with { Paragraphs = paragraphs });
                }
                if (cells != row.Cells) rows = rows.SetItem(rowIndex, row with { Cells = cells });
            }
            if (rows != table.Rows) tables = tables.SetItem(tableIndex, table with { Rows = rows });
        }
        return document with { Paragraphs = body, Tables = tables };
    }

    private static TextDocument RewriteAnchors(TextDocument before, TextDocument after, Func<TextRangePoint, bool, TextRangePoint> point,
        Func<TextRevision, TextRevision> revision)
    {
        var updates = TextNavigation.Bookmarks(before).ToDictionary(bookmark => bookmark.Id, bookmark =>
            bookmark.TableColumns is not null ? TextNavigation.NormalizeTableBookmark(after, bookmark) : bookmark with
            {
                Start = point(bookmark.Start, false), End = point(bookmark.End, bookmark.End != bookmark.Start)
            });
        var updated = TextNavigation.UpdateBookmarks(after, updates);
        return updated with
        {
            Revisions = Map(updated.Revisions, revision),
            Notes = Map(updated.Notes, note =>
            {
                var at = point(new(note.ParagraphId, note.Offset), false);
                return note with { ParagraphId = at.ParagraphId, Offset = at.Offset };
            }),
            CommentThreads = Map(updated.CommentThreads, thread =>
            {
                var anchor = thread.Anchor;
                if (!anchor.CanLocate) return thread;
                var start = point(anchor.StartPoint, false);
                var end = anchor.IsPoint ? start : point(anchor.EndPoint, true);
                return thread with { Anchor = anchor.WithRange(start, end) };
            }),
            EditableRanges = Map(updated.EditableRanges, range => range with
            {
                Start = point(range.Start, false), End = point(range.End, range.End != range.Start)
            }),
            FieldSpans = Map(updated.FieldSpans, field => field with
            {
                Start = point(field.Start, false), End = point(field.End, field.End != field.Start)
            })
        };
    }

    private static ImmutableArray<T> Map<T>(ImmutableArray<T> values, Func<T, T> rewrite) where T : class
    {
        ImmutableArray<T>.Builder? result = null;
        for (int index = 0; index < values.Length; index++)
        {
            var changed = rewrite(values[index]);
            if (!EqualityComparer<T>.Default.Equals(changed, values[index]))
            {
                result ??= values.ToBuilder();
                result[index] = changed;
            }
        }
        return result?.ToImmutable() ?? values;
    }

    private static int SumLengths(this ReadOnlySpan<TextParagraph> paragraphs)
    {
        int length = 0;
        foreach (var paragraph in paragraphs) length += paragraph.Text.Length;
        return length;
    }

    private static bool HasBlockContents(TextParagraph paragraph) => paragraph.Runs.Any(run => run.ContentControl?.Block == true);
    private static ImmutableArray<TextRun> NonEmpty(ImmutableArray<TextRun> runs) => runs.IsEmpty ? [new TextRun("")] : runs;
    internal static InvalidOperationException CannotChange() => new("请先审阅此段落边界上的修订，或调整跨越边界的域与批注。");
}
