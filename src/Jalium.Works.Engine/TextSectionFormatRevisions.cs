using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>Editable section properties. A null page or column layout on a later section follows its predecessor.</summary>
public sealed record TextSectionFormat(PageSetup? Page, TextSectionStart Start = TextSectionStart.NextPage,
    TextColumnLayout? Columns = null, int? PageNumberStart = null, TextLineNumbering? LineNumbering = null, TextDocumentGrid? DocumentGrid = null)
{
    /// <summary>Local first-page flag and band distances. Header and footer contents are shared with the live section.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PageHeaderFooter? BandProperties { get; init; }
}

/// <summary>The original layout of a section. A null anchor identifies the first section.</summary>
public sealed record TextSectionFormatRevision(Guid Id, string Author, DateTimeOffset? At, Guid? AfterParagraphId, TextSectionFormat Previous)
    : TextStructureRevision(Id, Author, At);

public abstract record TextSectionFormatEdit : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RevisionAuthor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RevisionTime { get; init; }
    internal abstract Guid? SectionAnchor { get; }
}

internal static class TextSectionFormatRevisions
{
    internal static int IndexOf(TextDocument document, Guid? anchor) => anchor is { } id
        ? DocumentValidation.FindIndex(document.SectionBreaks, item => item.AfterParagraphId == id) + 1
        : 0;

    internal static TextSectionFormat Capture(TextDocument document, int section)
    {
        if (section == 0)
            return new(document.Page, Columns: document.Columns, PageNumberStart: document.FirstPageNumber,
                LineNumbering: document.LineNumbering, DocumentGrid: document.DocumentGrid)
            {
                BandProperties = BandProperties(document.HeaderFooter)
            };
        var item = document.SectionBreaks[section - 1];
        return new(item.Page, item.Start, item.Columns, item.PageNumberStart, item.LineNumbering, item.DocumentGrid)
        {
            BandProperties = BandProperties(item.HeaderFooter)
        };
    }

    internal static PageHeaderFooter? BandProperties(PageHeaderFooter? bands) => bands is null ? null :
        new PageHeaderFooter(DifferentFirstPage: bands.DifferentFirstPage, HeaderDistance: bands.HeaderDistance, FooterDistance: bands.FooterDistance);

    internal static bool SameColumns(TextColumnLayout? first, TextColumnLayout? second) =>
        first == second || first is not null && second is not null && first with { CustomColumns = second.CustomColumns } == second &&
        (first.CustomColumns.IsDefaultOrEmpty && second.CustomColumns.IsDefaultOrEmpty ||
            !first.CustomColumns.IsDefault && !second.CustomColumns.IsDefault && first.CustomColumns.SequenceEqual(second.CustomColumns));

    internal static bool Same(TextSectionFormat first, TextSectionFormat second) =>
        first with { Columns = second.Columns } == second && SameColumns(first.Columns, second.Columns);

    internal static TextDocument Track(TextDocument before, TextDocument after, TextSectionFormatEdit edit)
    {
        if (!before.TrackTextRevisions || ReferenceEquals(before, after)) return after;
        Guid? anchor = edit.SectionAnchor;
        if (anchor.HasValue && (IndexOf(before, anchor) == 0 || IndexOf(after, anchor) == 0)) return after;
        var time = edit.RevisionTime ?? DateTimeOffset.UtcNow;
        string author = edit.RevisionAuthor ?? "Word SDK";
        if (!TextSectionBreakRevisions.HasDeletedSections(before)) return TrackAt(before, after, after, anchor, author, time);

        var oldSections = TextParagraphBoundaryProjection.Expand(before, out _);
        var newSections = TextParagraphBoundaryProjection.Expand(after, out _);
        var tail = TextSectionBreakRevisions.PhysicalSectionAnchor(before, oldSections, anchor);
        var start = TextSectionBreakRevisions.PhysicalStartAnchor(before, oldSections, anchor, tail);
        after = TrackAt(oldSections, newSections, after, start, author, time);
        return tail == start ? after : TrackAt(oldSections, newSections, after, tail, author, time);
    }

    private static TextDocument TrackAt(TextDocument before, TextDocument currentDocument, TextDocument after, Guid? anchor,
        string author, DateTimeOffset time)
    {
        int was = IndexOf(before, anchor);
        int next = IndexOf(currentDocument, anchor);
        var previous = Capture(before, was);
        var current = Capture(currentDocument, next);
        if (SameAt(before, was, previous, currentDocument, next, current)) return after;

        if (!TextRevisions.IsAuthor(author)) throw new InvalidDataException("请输入有效的修订作者。");
        var prior = before.StructureRevisions.OfType<TextSectionFormatRevision>().FirstOrDefault(item => item.AfterParagraphId == anchor);
        if (prior is not null)
        {
            if (prior.Author != author) throw ReviewFirst();
            return after with
            {
                StructureRevisions = SameAt(Restore(before, [prior]), was, prior.Previous, currentDocument, next, current)
                    ? after.StructureRevisions.Remove(prior) : after.StructureRevisions.Replace(prior, prior with { At = time })
            };
        }
        if (after.StructureRevisions.Length >= TextRevisions.Maximum)
            throw new InvalidOperationException("结构修订已达到容量限制。");
        return after with { StructureRevisions = after.StructureRevisions.Add(new TextSectionFormatRevision(Guid.NewGuid(), author, time, anchor, previous)) };
    }

    internal static TextDocument Restore(TextDocument document, IEnumerable<TextSectionFormatRevision> marks) =>
        Apply(document, marks.ToDictionary(item => item.AfterParagraphId ?? Guid.Empty, item => item.Previous));

    internal static TextDocument Apply(TextDocument document, Dictionary<Guid, TextSectionFormat> previous)
    {
        if (previous.Count == 0) return document;
        if (previous.TryGetValue(Guid.Empty, out var first))
        {
            document = document with
            {
                Page = first.Page ?? throw Invalid(), Columns = first.Columns, FirstPageNumber = first.PageNumberStart,
                LineNumbering = first.LineNumbering, DocumentGrid = first.DocumentGrid,
                HeaderFooter = RestoreBands(document.HeaderFooter, first.BandProperties, null)
            };
        }
        var bands = document.HeaderFooter;
        var breaks = document.SectionBreaks.ToBuilder();
        for (int index = 0; index < breaks.Count; index++)
        {
            var section = breaks[index];
            if (previous.TryGetValue(section.AfterParagraphId, out var layout))
            {
                section = section with
                {
                    Page = layout.Page, Start = layout.Start, Columns = layout.Columns, PageNumberStart = layout.PageNumberStart,
                    LineNumbering = layout.LineNumbering, DocumentGrid = layout.DocumentGrid,
                    HeaderFooter = RestoreBands(section.HeaderFooter, layout.BandProperties, bands)
                };
                breaks[index] = section;
            }
            bands = section.HeaderFooter ?? bands;
        }
        return document with { SectionBreaks = breaks.ToImmutable() };
    }

    private static PageHeaderFooter? RestoreBands(PageHeaderFooter? current, PageHeaderFooter? previous, PageHeaderFooter? inherited)
    {
        if (previous is null && current?.DifferentEvenPages != true && current?.Bands().Any() != true) return null;
        return (current ?? new PageHeaderFooter()) with
        {
            DifferentFirstPage = previous?.DifferentFirstPage == true,
            HeaderDistance = previous?.HeaderDistance ?? inherited?.HeaderDistance ?? 24,
            FooterDistance = previous?.FooterDistance ?? inherited?.FooterDistance ?? 24
        };
    }

    internal static void Validate(TextDocument document)
    {
        var formats = document.StructureRevisions.OfType<TextSectionFormatRevision>().ToArray();
        if (formats.Length == 0) return;
        var anchors = document.SectionBreaks.Select(section => section.AfterParagraphId).ToHashSet();
        var touched = new HashSet<Guid?>();
        foreach (var item in formats)
        {
            if (!touched.Add(item.AfterParagraphId) || item.Previous is null || !Enum.IsDefined(item.Previous.Start) ||
                item.AfterParagraphId is { } anchor && !anchors.Contains(anchor) ||
                item.AfterParagraphId is null && (item.Previous.Page is null || item.Previous.Start != TextSectionStart.NextPage) ||
                item.Previous.BandProperties != BandProperties(item.Previous.BandProperties))
                throw Invalid();
        }
        var original = Restore(document, formats);
        DocumentValidation.HeaderFooter(original.HeaderFooter);
        TextSections.Validate(original);
    }

    internal static void CheckEdit(TextDocument before, TextDocument after)
    {
        if (before.SectionBreaks == after.SectionBreaks && before.Page == after.Page && before.Columns == after.Columns &&
            before.FirstPageNumber == after.FirstPageNumber && before.LineNumbering == after.LineNumbering &&
            before.DocumentGrid == after.DocumentGrid && BandProperties(before.HeaderFooter) == BandProperties(after.HeaderFooter))
            return;

        if (TextSectionBreakRevisions.HasDeletedSections(before))
        {
            before = TextParagraphBoundaryProjection.Expand(before, out _);
            after = TextParagraphBoundaryProjection.Expand(after, out _);
        }
        foreach (var item in before.StructureRevisions.OfType<TextSectionFormatRevision>())
        {
            int was = IndexOf(before, item.AfterParagraphId);
            int next = IndexOf(after, item.AfterParagraphId);
            if (item.AfterParagraphId.HasValue && next == 0 ||
                !SameAt(before, was, Capture(before, was), after, next, Capture(after, next)))
                throw ReviewFirst();
        }
    }

    internal static bool SameAt(TextDocument before, int was, TextSectionFormat previous, TextDocument after, int next, TextSectionFormat current)
    {
        if (!Same(previous with { BandProperties = current.BandProperties }, current)) return false;
        if (previous.BandProperties == current.BandProperties) return true;
        // Inserting band text can materialize the inherited distances without changing the formatting.
        var left = before.GetSectionLayouts()[was].HeaderFooter ?? new PageHeaderFooter();
        var right = after.GetSectionLayouts()[next].HeaderFooter ?? new PageHeaderFooter();
        return BandProperties(left) == BandProperties(right);
    }

    internal static TextParagraph? Anchor(TextDocument document, Guid? afterParagraphId)
    {
        int index = afterParagraphId is { } id ? DocumentValidation.FindIndex(document.Paragraphs, item => item.Id == id) + 1 : 0;
        return document.Paragraphs.IsEmpty ? null : document.Paragraphs[Math.Min(index, document.Paragraphs.Length - 1)];
    }

    internal static bool RestartsNumbering(TextDocument document)
    {
        var revisions = document.StructureRevisions.OfType<TextSectionFormatRevision>()
            .Where(item => item.Previous.PageNumberStart is null).Select(item => item.AfterParagraphId).ToHashSet();
        if (revisions.Count != 0 && TextSectionBreakRevisions.HasDeletedSections(document))
            document = TextParagraphBoundaryProjection.Expand(document, out _);
        return revisions.Contains(null) && document.FirstPageNumber.HasValue ||
            document.SectionBreaks.Any(section => section.PageNumberStart.HasValue && revisions.Contains(section.AfterParagraphId));
    }

    private static InvalidDataException Invalid() => new("分节版式修订的数据无效。");
    private static InvalidOperationException ReviewFirst() => new("请先审阅此节的版式修订。");
}
