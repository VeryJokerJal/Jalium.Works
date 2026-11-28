using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordHeadingReferenceKind { Text, Number, Page }

/// <summary>A body heading and its optional native paragraph number.</summary>
public sealed record WordHeadingReferenceTarget(Guid ParagraphId, int Level, string Title, string? Number);

public static partial class WordSdk
{
    /// <summary>Lists the body headings that can be selected as cross-reference targets.</summary>
    public static ImmutableArray<WordHeadingReferenceTarget> GetHeadingReferenceTargets(WorksSession session, long? revision = null) =>
        HeadingReferenceTargets(GetDocument(session, revision));

    /// <summary>Inserts a native link to a heading's name, paragraph number or page label.</summary>
    public static Task<WordFieldUpdate> InsertHeadingReferenceAsync(WorksSession session, Guid paragraphId, int offset,
        Guid headingId, WordHeadingReferenceKind kind, CancellationToken cancellationToken = default) =>
        RunStructureEditAsync(session, source => InsertHeadingReference(source, paragraphId, offset, headingId, kind), cancellationToken);

    internal static ImmutableArray<WordHeadingReferenceTarget> HeadingReferenceTargets(TextDocument document)
    {
        var styles = new TextStyleResolver(document.Styles);
        var numbering = TextNumbering.Resolve(document);
        var result = ImmutableArray.CreateBuilder<WordHeadingReferenceTarget>();
        foreach (var paragraph in document.Paragraphs)
        {
            int level = HeadingLevel(paragraph, styles);
            if (level is < 1 or > 9) continue;
            string title = paragraph.Text.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
            if (title.Length == 0) continue;
            string? number = numbering.TryGetValue(paragraph.Id, out var marker) && marker.Text.Length > 0
                ? TextReferenceFields.ParagraphNumber(numbering, paragraph.Id) : null;
            result.Add(new(paragraph.Id, level, title, number));
        }
        return result.ToImmutable();
    }

    internal static StructureEdit InsertHeadingReference(DocumentSnapshot source, Guid paragraphId, int offset,
        Guid headingId, WordHeadingReferenceKind kind)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        var document = CaptionDocument(source);
        var paragraphs = document.Paragraphs;
        int targetIndex = IndexOf(paragraphs, headingId);
        int insertionIndex = IndexOf(paragraphs, paragraphId);
        var heading = paragraphs[targetIndex];
        if (HeadingLevel(heading, new TextStyleResolver(document.Styles)) is < 1 or > 9 || string.IsNullOrWhiteSpace(heading.Text))
            throw new ArgumentException("请选择包含文字的正文标题。", nameof(headingId));
        if (paragraphId == headingId) throw new InvalidOperationException("请在目标标题以外插入交叉引用。");
        if (kind == WordHeadingReferenceKind.Number &&
            TextNumbering.Resolve(document).GetValueOrDefault(headingId) is not { Text.Length: > 0 })
            throw new InvalidOperationException("该标题尚无自动编号。");

        var existing = heading.Bookmarks.FirstOrDefault(mark => TextHeadingReferences.IsHeadingBookmark(mark.Name));
        string name = existing?.Name ?? TextHeadingReferences.BookmarkName(heading.Id);
        if (existing is null)
        {
            var names = TextComments.Paragraphs(document).SelectMany(paragraph => paragraph.Bookmarks)
                .Select(mark => mark.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            while (!names.Add(name)) name = TextHeadingReferences.BookmarkName(Guid.NewGuid());
            paragraphs = paragraphs.SetItem(targetIndex, heading with { Bookmarks = heading.Bookmarks.Add(new(Guid.NewGuid(), name, 0, heading.Text.Length)) });
        }
        string code = kind switch
        {
            WordHeadingReferenceKind.Number => $" REF {name} \\n \\h ",
            WordHeadingReferenceKind.Page => $" PAGEREF {name} \\h ",
            _ => $" REF {name} \\h "
        };
        paragraphs = paragraphs.SetItem(insertionIndex, InsertReferenceField(paragraphs[insertionIndex], offset, code));
        return new(source with { Document = document with { Paragraphs = paragraphs } }, null);
    }

    private static TextParagraph InsertReferenceField(TextParagraph paragraph, int offset, string code)
    {
        if (offset < 0 || offset > paragraph.Text.Length || !TextNavigation.Boundary(paragraph.Text, offset))
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (paragraph.Fields.Any(field => field.Start < offset && offset < field.Start + field.Length) ||
            paragraph.Links.Any(link => link.Start < offset && offset < link.Start + link.Length))
            throw new InvalidOperationException("请将插入点移到现有域或链接之外。");
        var edited = TextNavigation.ReplaceRunsAt(paragraph, TextFields.ReplaceRuns(paragraph, offset, offset, "…"),
            offset, offset, 1, preserveFields: true);
        var field = new TextField(Guid.NewGuid(), offset, 1, new(code, Dirty: true));
        return edited with { Fields = [.. edited.Fields.Add(field).OrderBy(item => item.Start)] };
    }
}
