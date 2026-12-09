using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

internal static class WordReviewSections
{
    internal static Guid? Anchor(TextDocument document, int index) => index == 0 ? null : document.SectionBreaks[index - 1].AfterParagraphId;

    internal static bool Aligned(TextDocument original, TextDocument revised, Dictionary<Guid, Guid> afterToBefore) =>
        original.SectionBreaks.Length == revised.SectionBreaks.Length && original.SectionBreaks.Zip(revised.SectionBreaks)
            .All(pair => afterToBefore.TryGetValue(pair.Second.AfterParagraphId, out Guid mapped) && mapped == pair.First.AfterParagraphId);

    internal static TextDocument WithoutFormats(TextDocument document) => document with
    {
        Page = new(), FirstPageNumber = null, Columns = null, LineNumbering = null, DocumentGrid = null,
        HeaderFooter = Reset(document.HeaderFooter),
        SectionBreaks = [.. document.SectionBreaks.Select(item => new TextSectionBreak(item.AfterParagraphId,
            HeaderFooter: Reset(item.HeaderFooter), Decorations: item.Decorations))]
    };

    private static PageHeaderFooter? Reset(PageHeaderFooter? bands) =>
        bands is not null && (bands.DifferentEvenPages || bands.Bands().Any())
            ? bands with { DifferentFirstPage = false, HeaderDistance = 24, FooterDistance = 24 } : null;

    internal static bool CompareBreaks(WordReviewContent original, WordReviewContent revised, Dictionary<Guid, Guid> beforeToAfter,
        string author, DateTimeOffset time, ImmutableArray<TextStructureRevision>.Builder revisions,
        ImmutableArray<WordReviewChange>.Builder changes, CancellationToken token)
    {
        var before = original.Document;
        var after = revised.Document;
        if (before.StructureRevisions.Any(item => item is TextSectionBreakRevision) ||
            revisions.Any(item => item is TextBoundaryRevision or TextSectionFormatRevision) ||
            (before.HeaderFooter?.DifferentEvenPages == true) != (after.HeaderFooter?.DifferentEvenPages == true) ||
            before.SectionBreaks.Any(item => !beforeToAfter.ContainsKey(item.AfterParagraphId)))
            return false;

        var remapped = before.SectionBreaks.Select(item => item with { AfterParagraphId = beforeToAfter[item.AfterParagraphId] }).ToArray();
        var oldAnchors = remapped.Select(item => item.AfterParagraphId).ToHashSet();
        var newAnchors = after.SectionBreaks.Select(item => item.AfterParagraphId).ToHashSet();
        var added = after.SectionBreaks.Where(item => !oldAnchors.Contains(item.AfterParagraphId)).ToArray();
        var removed = remapped.Where(item => !newAnchors.Contains(item.AfterParagraphId)).ToArray();
        if (added.Length + removed.Length == 0 || revisions.Count + added.Length + removed.Length > TextRevisions.Maximum) return false;

        var physical = TextSections.WithRaw(after with { StructureRevisions = [], Assets = after.Assets
                .AddRange(before.Assets.Where(item => !after.Assets.ContainsKey(item.Key))) }, TextSections.Raw(before, 0),
            TextSections.InBodyOrder(after.Paragraphs, [.. remapped, .. added]));
        var marks = added.Select(item => Mark(item, false)).Concat(removed.Select(item => Mark(item, true))).ToArray();
        TextDocument visible;
        try
        {
            TextSections.Validate(physical);
            visible = TextParagraphBoundaryProjection.Collapse(physical, marks);
            if (!WordReviewContent.Same(TextSections.Raw(visible, 0), TextSections.Raw(after, 0)) ||
                !visible.SectionBreaks.Zip(after.SectionBreaks).All(pair => WordReviewContent.Same(pair.First, pair.Second)))
                return false;
            TextStructureRevisions.Validate(visible);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
        {
            return false;
        }

        revisions.AddRange(visible.StructureRevisions);
        var oldPositions = beforeToAfter.ToDictionary(pair => pair.Value, pair => pair.Key);
        var oldParagraphs = before.Paragraphs.ToDictionary(item => item.Id);
        var newParagraphs = after.Paragraphs.ToDictionary(item => item.Id);
        foreach (var mark in marks)
        {
            token.ThrowIfCancellationRequested();
            var where = revised.Paragraph(newParagraphs[mark.ParagraphId], summary: mark.Removed ? "删除分节符" : "插入分节符");
            var originalPlace = oldPositions.TryGetValue(mark.ParagraphId, out var prior)
                ? original.Paragraph(oldParagraphs[prior], summary: "分节位置") : null;
            changes.Add(new(WordReviewPart.SectionStructure, mark.Removed ? DocumentChangeKind.Removed : DocumentChangeKind.Added,
                originalPlace, where, HasRevision: true));
        }
        return true;

        PhysicalParagraphMark Mark(TextSectionBreak section, bool deleted) =>
            new(Guid.NewGuid(), author, time, section.AfterParagraphId, deleted, Kind: TextBoundaryKind.Section);
    }

    internal static void Compare(WordReviewContent original, WordReviewContent revised, string author, DateTimeOffset time,
        ImmutableArray<TextStructureRevision>.Builder revisions, ImmutableArray<WordReviewChange>.Builder changes, CancellationToken token)
    {
        var before = original.Document;
        var after = revised.Document;
        var existing = revisions.OfType<TextSectionFormatRevision>().ToDictionary(item => item.AfterParagraphId ?? Guid.Empty);
        var firstRevision = revisions.Count;
        var firstChange = changes.Count;
        var leftLayouts = before.GetSectionLayouts();
        var rightLayouts = after.GetSectionLayouts();
        for (int index = 0; index < leftLayouts.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            Guid? anchor = Anchor(after, index);
            var previous = TextSectionFormatRevisions.Capture(before, index);
            var next = TextSectionFormatRevisions.Capture(after, index);
            if (TextSectionFormatRevisions.SameAt(before, index, previous, after, index, next)) continue;
            bool tracked;
            if (existing.TryGetValue(anchor ?? Guid.Empty, out var mark))
                tracked = TextSectionFormatRevisions.Same(mark.Previous, previous);
            else if (revisions.Count < TextRevisions.Maximum)
            {
                revisions.Add(new TextSectionFormatRevision(Guid.NewGuid(), author, time, anchor, previous));
                tracked = true;
            }
            else tracked = false;
            changes.Add(new(WordReviewPart.SectionFormat, DocumentChangeKind.Modified,
                Fragment(original, index, leftLayouts[index]), Fragment(revised, index, rightLayouts[index]), tracked));
        }
        if (revisions.Count == firstRevision) return;
        try
        {
            var candidate = after with { StructureRevisions = revisions.ToImmutable() };
            TextSectionFormatRevisions.Validate(TextParagraphBoundaryProjection.Expand(candidate, out _));
        }
        catch (InvalidDataException)
        {
            // Different document-wide settings can make the original layout invalid in the revised document.
            revisions.Count = firstRevision;
            for (int index = firstChange; index < changes.Count; index++) changes[index] = changes[index] with { HasRevision = false };
        }
    }

    internal static string ChangedProperties(TextSectionFormat before, TextSectionFormat after)
    {
        var changes = new List<string>();
        if (before.Page != after.Page) changes.Add("纸张和页边距");
        if (!TextSectionFormatRevisions.SameColumns(before.Columns, after.Columns)) changes.Add("分栏");
        if (before.Start != after.Start) changes.Add("起始方式");
        if (before.PageNumberStart != after.PageNumberStart) changes.Add("页码");
        if (before.LineNumbering != after.LineNumbering) changes.Add("行号");
        if (before.DocumentGrid != after.DocumentGrid) changes.Add("文字网格");
        if (before.BandProperties != after.BandProperties) changes.Add("页眉页脚版式");
        return string.Join("、", changes);
    }

    internal static WordReviewFragment Fragment(WordReviewContent content, int index, TextSectionLayout layout)
    {
        string start = layout.Start switch
        {
            TextSectionStart.Continuous => "连续", TextSectionStart.NextColumn => "下一栏",
            TextSectionStart.OddPage => "奇数页", TextSectionStart.EvenPage => "偶数页", _ => "下一页"
        };
        var page = layout.Page;
        string summary = FormattableString.Invariant(
            $"纸张 {page.Width:0.##} × {page.Height:0.##} pt · 边距 {page.Left:0.##}/{page.Top:0.##}/{page.Right:0.##}/{page.Bottom:0.##} pt · {layout.Columns.Count} 栏 · {start}");
        if (layout.PageNumberStart is { } number) summary += $" · 页码从 {number} 起";
        if (layout.LineNumbering is { } lines) summary += $" · 行号 {lines.Start} 起，每 {lines.CountBy} 行";
        if (layout.DocumentGrid is { } grid) summary += grid.LinePitch is { } pitch ? $" · 网格 {pitch:0.##} pt" : " · 文字网格";
        if (layout.HeaderFooter?.DifferentFirstPage == true) summary += " · 首页页眉页脚不同";
        var anchor = TextSectionFormatRevisions.Anchor(content.Document, Anchor(content.Document, index));
        return anchor is null ? new($"第 {index + 1} 节", summary)
            : content.Paragraph(anchor, summary: summary) with { Location = $"第 {index + 1} 节" };
    }
}
