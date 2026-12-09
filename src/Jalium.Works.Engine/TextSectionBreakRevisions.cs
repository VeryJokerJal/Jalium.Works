using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>The physical section layouts on both sides of a pending deletion.</summary>
public sealed record TextSectionBreakArchive(TextSectionBreak Before, TextSectionBreak After, TextSectionBreak EffectiveAfter);

/// <summary>A section mark, with a paragraph split or join when it occurs inside the text of a paragraph.</summary>
public sealed record TextSectionBreakRevision(Guid Id, string Author, DateTimeOffset? At, Guid ParagraphId,
    TextSectionBreakArchive? Removed = null, Guid? FollowingParagraphId = null, int? RemovedOffset = null, TextParagraph? RemovedParagraph = null)
    : TextBoundaryRevision(Id, Author, At, ParagraphId, FollowingParagraphId, RemovedOffset, RemovedParagraph)
{
    [JsonIgnore]
    public override bool IsDeletion => Removed is not null;

    /// <summary>The native Word merge adopts the following section's start type.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AdoptFollowingStart { get; init; }
    internal override TextBoundaryKind Kind => FollowingParagraphId.HasValue || RemovedParagraph is not null
        ? TextBoundaryKind.SectionAndParagraph : TextBoundaryKind.Section;
}

/// <summary>Inserts a section at a UTF-16 position in the main body. PrefixId is used if the containing paragraph is split.</summary>
public sealed record InsertTextSectionBreak(Guid ParagraphId, int Offset, Guid PrefixId, TextSectionStart Start = TextSectionStart.NextPage) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RevisionAuthor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RevisionTime { get; init; }
    public override ImmutableArray<Guid> Targets => [ParagraphId, PrefixId];

    internal override OfficeDocument Apply(OfficeDocument document) => document is TextDocument text
        ? TextSectionBreakRevisions.InsertAt(text, this) : throw new InvalidOperationException("当前文档不支持分节。");
}

internal static class TextSectionBreakRevisions
{
    internal static TextDocument InsertAt(TextDocument document, InsertTextSectionBreak edit)
    {
        int index = DocumentValidation.FindIndex(document.Paragraphs, item => item.Id == edit.ParagraphId);
        if (index < 0) throw new EditConflictException("要分节的正文段落已移除。");
        var paragraph = document.Paragraphs[index];
        if (!TextComments.ValidRange(paragraph.Text, edit.Offset, 0) || edit.PrefixId == Guid.Empty || !Enum.IsDefined(edit.Start))
            throw Invalid();

        Guid? anchor = edit.Offset > 0 && edit.Offset == paragraph.Text.Length ? paragraph.Id : null;
        if (edit.Offset == 0 && index > 0)
        {
            Guid preceding = document.Paragraphs[index - 1].Id;
            if (!document.Tables.Any(table => table.ParentCellId is null && table.AfterParagraphId == preceding))
                anchor = preceding;
        }
        if (anchor is { } after && !document.SectionBreaks.Any(section => section.AfterParagraphId == after))
            return (TextDocument)new SetTextSectionBreak(new(after, edit.Start))
                { RevisionAuthor = edit.RevisionAuthor, RevisionTime = edit.RevisionTime }.Apply(document);

        var target = TextParagraphBoundaries.PhysicalPoint(document, paragraph, edit.Offset);
        var physical = TextParagraphBoundaryProjection.Expand(document, out var marks);
        physical = TextParagraphBoundaryProjection.InsertSplit(physical, target.ParagraphId, target.Offset, edit.PrefixId);
        physical = physical with
        {
            SectionBreaks = TextSections.InBodyOrder(physical.Paragraphs, physical.SectionBreaks.Add(new(edit.PrefixId, edit.Start)))
        };
        TextSections.Validate(physical);
        if (document.TrackTextRevisions)
        {
            if (document.StructureRevisions.Length >= TextRevisions.Maximum) throw Invalid();
            marks = marks.Add(NewMark(edit.PrefixId, edit.RevisionAuthor, edit.RevisionTime, removed: false) with
                { Kind = TextBoundaryKind.SectionAndParagraph, AdoptFollowingStart = true });
        }
        return TextParagraphBoundaryProjection.Collapse(physical, marks);
    }
    internal static TextDocument Insert(TextDocument before, TextDocument after, Guid anchor, string? author, DateTimeOffset? at)
    {
        if (before.StructureRevisions.OfType<TextSectionBreakRevision>().Any(item => item.Kind == TextBoundaryKind.Section && item.ParagraphId == anchor))
            throw ReviewFirst();
        if (!before.TrackTextRevisions) return after;
        var mark = NewMark(anchor, author, at, removed: false);
        if (before.StructureRevisions.Length >= TextRevisions.Maximum) throw Invalid();
        return after with
        {
            StructureRevisions = after.StructureRevisions.Add(new TextSectionBreakRevision(mark.Id, mark.Author, mark.At, anchor))
        };
    }

    internal static TextDocument Remove(TextDocument text, Guid anchor, string? author, DateTimeOffset? at)
    {
        if (!text.SectionBreaks.Any(item => item.AfterParagraphId == anchor)) return text;
        var physical = TextParagraphBoundaryProjection.Expand(text, out var marks);
        var sectionMark = marks.FirstOrDefault(item => item.HasSection && item.ParagraphId == anchor);
        bool tracking = text.TrackTextRevisions;
        var mark = NewMark(anchor, author, at, removed: true);
        if (sectionMark.Id != Guid.Empty)
        {
            if (sectionMark.Removed || tracking && sectionMark.Author != mark.Author) throw ReviewFirst();
            marks = marks.Replace(sectionMark, sectionMark with { Removed = true, Pending = false });
        }
        else
        {
            if (tracking && text.StructureRevisions.Length >= TextRevisions.Maximum) throw Invalid();
            marks = marks.Add(mark with { Pending = tracking });
        }
        return TextParagraphBoundaryProjection.Collapse(physical, marks);
    }

    private static PhysicalParagraphMark NewMark(Guid anchor, string? author, DateTimeOffset? at, bool removed)
    {
        author ??= "Word SDK";
        if (!TextRevisions.IsAuthor(author)) throw new InvalidDataException("请输入有效的修订作者。");
        return new(Guid.NewGuid(), author, at ?? DateTimeOffset.UtcNow, anchor, removed, Kind: TextBoundaryKind.Section);
    }

    internal static TextDocument Expand(TextDocument visible, TextDocument physical, IEnumerable<TextSectionBreakRevision> boundaries)
    {
        var removed = boundaries.Where(mark => mark.IsDeletion).ToArray();
        if (removed.Length == 0) return physical;
        var positions = physical.Paragraphs.Select((paragraph, index) => (paragraph.Id, index))
            .ToDictionary(item => item.Id, item => item.index);
        if (removed.Any(item => !positions.ContainsKey(item.PhysicalEnd))) throw Invalid();
        var ordered = removed.OrderBy(item => positions[item.PhysicalEnd]).ToArray();
        var breaks = ImmutableArray.CreateBuilder<TextSectionBreak>(visible.SectionBreaks.Length + ordered.Length);
        var first = TextSections.Raw(visible, 0);
        int next = 0;
        for (int sectionIndex = 0; sectionIndex <= visible.SectionBreaks.Length; sectionIndex++)
        {
            var current = TextSections.Raw(visible, sectionIndex);
            int end = sectionIndex == visible.SectionBreaks.Length ? int.MaxValue
                : positions.GetValueOrDefault(visible.SectionBreaks[sectionIndex].AfterParagraphId, -1);
            int start = next;
            while (next < ordered.Length && positions[ordered[next].PhysicalEnd] < end) next++;
            if (start == next) { Append(current); continue; }

            int startOwner = start - 1;
            for (int index = start; index < next; index++)
                if (ordered[index].AdoptFollowingStart) startOwner = index;
            var head = ordered[start].Removed!.Before with { AfterParagraphId = current.AfterParagraphId };
            Append(WithVisibleStart(head, start - 1));
            for (int index = start; index < next - 1; index++)
                Append(WithVisibleStart(ordered[index + 1].Removed!.Before with { AfterParagraphId = ordered[index].PhysicalEnd }, index));
            Append(WithVisibleStart(RecoverTail(ordered[next - 1].Removed!, current), next - 1));

            TextSectionBreak WithVisibleStart(TextSectionBreak section, int owner) =>
                owner == startOwner && current.AfterParagraphId != Guid.Empty ? section with { Start = current.Start } : section;
        }
        if (next != ordered.Length) throw Invalid();
        return TextSections.WithRaw(physical, first, breaks.MoveToImmutable());

        void Append(TextSectionBreak layout)
        {
            if (layout.AfterParagraphId == Guid.Empty) first = layout;
            else breaks.Add(layout);
        }
    }

    private static TextSectionBreak RecoverTail(TextSectionBreakArchive archive, TextSectionBreak live)
    {
        var raw = archive.After;
        var seen = archive.EffectiveAfter;
        return raw with
        {
            Page = live.Page == seen.Page ? raw.Page : live.Page,
            HeaderFooter = RestoreBandLinks(raw.HeaderFooter, seen.HeaderFooter, live.HeaderFooter),
            PageNumberStart = live.PageNumberStart == seen.PageNumberStart ? raw.PageNumberStart : live.PageNumberStart,
            Decorations = live.Decorations == seen.Decorations ? raw.Decorations : live.Decorations,
            Columns = TextSectionFormatRevisions.SameColumns(live.Columns, seen.Columns) ? raw.Columns : live.Columns,
            LineNumbering = live.LineNumbering == seen.LineNumbering ? raw.LineNumbering : live.LineNumbering,
            DocumentGrid = live.DocumentGrid == seen.DocumentGrid ? raw.DocumentGrid : live.DocumentGrid
        };
    }

    private static PageHeaderFooter? RestoreBandLinks(PageHeaderFooter? raw, PageHeaderFooter? seen, PageHeaderFooter? live)
    {
        if (live is not null) live = live with { DifferentEvenPages = false };
        if (live == seen) return raw;
        if (live is null) return null;
        return live with
        {
            Header = live.Header == seen?.Header ? raw?.Header : live.Header,
            Footer = live.Footer == seen?.Footer ? raw?.Footer : live.Footer,
            FirstHeader = live.FirstHeader == seen?.FirstHeader ? raw?.FirstHeader : live.FirstHeader,
            FirstFooter = live.FirstFooter == seen?.FirstFooter ? raw?.FirstFooter : live.FirstFooter,
            EvenHeader = live.EvenHeader == seen?.EvenHeader ? raw?.EvenHeader : live.EvenHeader,
            EvenFooter = live.EvenFooter == seen?.EvenFooter ? raw?.EvenFooter : live.EvenFooter
        };
    }

    internal static TextDocument Collapse(TextDocument physical, IEnumerable<PhysicalParagraphMark> marks,
        out Dictionary<Guid, TextSectionBreakArchive> archives)
    {
        archives = [];
        var removed = marks.Where(item => item.HasSection && item.Removed).ToDictionary(item => item.ParagraphId);
        if (removed.Count == 0) return physical;
        var permanent = removed.Values.Where(item => !item.Pending).Select(item => item.ParagraphId).ToHashSet();
        var nativeStarts = removed.Values.Where(item => item.AdoptFollowingStart).Select(item => item.ParagraphId).ToHashSet();
        if (permanent.Count != 0) physical = CommitRemovals(physical, permanent, nativeStarts);
        var candidates = removed.Values.Where(item => item.Pending).Select(item => item.ParagraphId).ToHashSet();
        if (candidates.Count == 0) return physical;
        var layouts = TextSections.Resolve(physical);
        for (int index = 0; index < physical.SectionBreaks.Length; index++)
        {
            var section = physical.SectionBreaks[index];
            if (!candidates.Contains(section.AfterParagraphId)) continue;
            archives.Add(section.AfterParagraphId, new(TextSections.Raw(physical, index), section,
                TextSections.Materialize(section, layouts[index + 1])));
        }
        if (archives.Count != candidates.Count) throw Invalid();
        return TextSections.WithoutBreaks(physical, candidates, nativeStarts);
    }

    private static TextDocument CommitRemovals(TextDocument physical, HashSet<Guid> removed, HashSet<Guid> nativeStarts)
    {
        var projected = TextSections.WithoutBreaks(physical, removed, nativeStarts);
        var formats = physical.StructureRevisions.OfType<TextSectionFormatRevision>().ToDictionary(item => item.AfterParagraphId ?? Guid.Empty);
        if (formats.Count == 0) return projected;
        var original = TextSectionFormatRevisions.Restore(physical, formats.Values);
        var previous = TextSections.WithoutBreaks(original, removed, nativeStarts);
        var retained = physical.StructureRevisions.Where(item => item is not TextSectionFormatRevision).ToImmutableArray().ToBuilder();
        int destination = 0;
        for (int index = 0; index <= physical.SectionBreaks.Length; index++)
        {
            if (index < physical.SectionBreaks.Length && removed.Contains(physical.SectionBreaks[index].AfterParagraphId)) continue;
            Guid from = index == 0 ? Guid.Empty : physical.SectionBreaks[index - 1].AfterParagraphId;
            if (formats.TryGetValue(from, out var mark))
            {
                Guid? anchor = destination == 0 ? null : projected.SectionBreaks[destination - 1].AfterParagraphId;
                var prior = from == (anchor ?? Guid.Empty) ? mark.Previous : TextSectionFormatRevisions.Capture(previous, destination);
                retained.Add(mark with { AfterParagraphId = anchor, Previous = prior });
            }
            destination++;
        }
        return projected with { StructureRevisions = retained.ToImmutable() };
    }

    internal static bool HasDeletedSections(TextDocument document) =>
        document.StructureRevisions.Any(item => item is TextSectionBreakRevision { IsDeletion: true });

    internal static Guid? PhysicalSectionAnchor(TextDocument visible, TextDocument physical, Guid? anchor)
    {
        int end = anchor is { } id ? TextSectionFormatRevisions.IndexOf(visible, id) : 0;
        if (end == visible.SectionBreaks.Length) return physical.SectionBreaks.IsEmpty ? null : physical.SectionBreaks[^1].AfterParagraphId;
        int index = TextSectionFormatRevisions.IndexOf(physical, visible.SectionBreaks[end].AfterParagraphId) - 1;
        return index > 0 ? physical.SectionBreaks[index - 1].AfterParagraphId : null;
    }

    internal static Guid? PhysicalStartAnchor(TextDocument visible, TextDocument physical, Guid? anchor, Guid? tail)
    {
        if (anchor is null || tail == anchor) return anchor;
        int first = TextSectionFormatRevisions.IndexOf(physical, anchor);
        int last = TextSectionFormatRevisions.IndexOf(physical, tail);
        var adopted = visible.StructureRevisions.OfType<TextSectionBreakRevision>()
            .Where(item => item.IsDeletion && item.AdoptFollowingStart).Select(item => item.PhysicalEnd).ToHashSet();
        for (int index = last; index > first; index--)
            if (adopted.Contains(physical.SectionBreaks[index - 1].AfterParagraphId))
                return physical.SectionBreaks[index - 1].AfterParagraphId;
        return anchor;
    }

    internal static bool HasStartCompatibilityDifference(TextDocument document)
    {
        var logical = document.StructureRevisions.OfType<TextSectionBreakRevision>()
            .Where(item => !item.AdoptFollowingStart).Select(item => item.PhysicalEnd).ToHashSet();
        if (logical.Count == 0) return false;
        var physical = TextParagraphBoundaryProjection.Expand(document, out _);
        return physical.SectionBreaks.Zip(physical.SectionBreaks.Skip(1)).Any(pair =>
            logical.Contains(pair.Second.AfterParagraphId) && pair.First.Start != pair.Second.Start);
    }

    internal static IEnumerable<TextPageDecorations> RetainedDecorations(TextDocument document)
    {
        foreach (var mark in document.StructureRevisions.OfType<TextSectionBreakRevision>())
        {
            if (mark.Removed is not { } archive) continue;
            if (archive.Before.Decorations is { } before) yield return before;
            if (archive.After.Decorations is { } after) yield return after;
            if (archive.EffectiveAfter.Decorations is { } effective) yield return effective;
        }
    }

    internal static InvalidDataException Invalid() => new("分节符修订的数据无效。");
    private static InvalidOperationException ReviewFirst() => new("请先审阅此分节符上的修订。");
}
