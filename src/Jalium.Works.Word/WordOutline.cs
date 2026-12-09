using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordOutlineEntryKind { Heading, Bookmark, ContentsMark }

/// <summary>A heading or bookmark at its logical document location and its actual fixed-page location.</summary>
public sealed record WordOutlineEntry(Guid Id, WordOutlineEntryKind Kind, string Title, int Level, Guid? ParentHeadingId,
    Guid ParagraphId, int Offset, int Length, int PageNumber, int PageLabel, double Top)
{
    public string? ContentsType { get; init; }
    public TextRangePoint? BookmarkEnd { get; init; }
}

public sealed record WordOutline(Guid DocumentId, long Revision, int PageCount, ImmutableArray<WordOutlineEntry> Entries);

public sealed record WordContentsOptions(string Title = "目录", bool IncludeBookmarks = false);

public static partial class WordSdk
{
    /// <summary>Locates headings and bookmarks in the fixed layout for a specific document revision.</summary>
    public static Task<WordOutline> GetOutlineAsync(WorksSession session, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return BuildOutlineAsync(session.GetSnapshot(revision), cancellationToken);
    }

    internal static async Task<WordOutline> BuildOutlineAsync(DocumentSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("仅文字文档支持标题和书签导航。", nameof(snapshot));
        var entries = OutlineEntries(document);
        var layout = await LocateAsync(snapshot, entries, token).ConfigureAwait(false);
        return new(document.Id, snapshot.Revision, layout.PageCount, layout.Entries);
    }

    internal static ImmutableArray<WordOutlineEntry> OutlineEntries(TextDocument document, Func<TextParagraph, int>? levelOverride = null)
    {
        var result = ImmutableArray.CreateBuilder<WordOutlineEntry>();
        var headings = new Stack<WordOutlineEntry>();
        var styles = new TextStyleResolver(document.Styles);
        foreach (var paragraph in ParagraphsInReadingOrder(document))
        {
            int level = levelOverride?.Invoke(paragraph) ?? HeadingLevel(paragraph, styles);
            if (level > 0)
            {
                string title = paragraph.Text.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
                if (title.Length > 0)
                {
                    while (headings.TryPeek(out var previous) && previous.Level >= level) headings.Pop();
                    var parent = headings.PeekOrDefault();
                    var heading = new WordOutlineEntry(paragraph.Id, WordOutlineEntryKind.Heading, title, level,
                        parent?.Id, paragraph.Id, 0, 0, 0, 0, 0);
                    headings.Push(heading);
                    result.Add(heading);
                }
            }
            var currentHeading = headings.PeekOrDefault();
            var anchors = new List<WordOutlineEntry>();
            foreach (var bookmark in paragraph.Bookmarks)
            {
                anchors.Add(new(bookmark.Id, WordOutlineEntryKind.Bookmark, bookmark.Name, (currentHeading?.Level ?? 0) + 1,
                    currentHeading?.Id, paragraph.Id, bookmark.Start, bookmark.Length, 0, 0, 0)
                    { BookmarkEnd = bookmark.End ?? new(paragraph.Id, bookmark.Start + bookmark.Length) });
            }
            foreach (var field in paragraph.Fields)
                if (WordFieldCode.Parse(field.Definition) is { Kind: WordFieldKind.ContentsMark } mark)
                    anchors.Add(new WordOutlineEntry(field.Id, WordOutlineEntryKind.ContentsMark, mark.Target!, mark.FirstLevel,
                        currentHeading?.Id, paragraph.Id, field.Start, 0, 0, 0, 0) { ContentsType = mark.MarkType });
            result.AddRange(anchors.OrderBy(item => item.Offset));
        }
        return result.ToImmutable();
    }

    private static IEnumerable<TextParagraph> ParagraphsInReadingOrder(TextDocument document) =>
        new TextTableHierarchy(document.Tables).BodyParagraphs(document.Paragraphs);

    private static async Task<(int PageCount, ImmutableArray<WordOutlineEntry> Entries)> LocateAsync(DocumentSnapshot snapshot,
        ImmutableArray<WordOutlineEntry> entries, CancellationToken token)
    {
        var layout = await DocumentOutput.LocateWordAnchorsAsync(snapshot,
            entries.Select(entry => new WordLayoutAnchor(entry.ParagraphId, entry.Offset)), token).ConfigureAwait(false);
        return (layout.PageCount, [.. entries.Select(entry => layout.Locations.TryGetValue(new(entry.ParagraphId, entry.Offset), out var page)
            ? entry with { PageNumber = page.Page, PageLabel = page.PageLabel, Top = page.Top }
            : throw new InvalidDataException("无法在文字版式中定位目录条目。"))]);
    }

    /// <summary>Writes a DOCX copy with the existing document and linked table of contents for the selected revision.</summary>
    public static async Task<WriteReceipt> WriteWithTableOfContentsAsync(WorksSession session, Stream output,
        WordContentsOptions? options = null, long? revision = null, bool allowLoss = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite) throw new ArgumentException("输出流需要可写。", nameof(output));
        if (!allowLoss && session.Compatibility.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss))
            throw new CompatibilityException(new SavePreview(DocumentFormat.Docx, session.Compatibility));
        options ??= new();
        if (string.IsNullOrWhiteSpace(options.Title) || options.Title.IndexOfAny(['\r', '\n', '\t']) >= 0)
            throw new ArgumentException("目录标题应填写在同一行。", nameof(options));
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("仅文字文档支持目录。", nameof(session));
        var entries = OutlineEntries(document).Where(entry => options.IncludeBookmarks || entry.Kind != WordOutlineEntryKind.Bookmark).ToImmutableArray();
        if (entries.IsEmpty) throw new InvalidOperationException("没有可写入目录的标题或书签。");
        var (anchored, names) = MakeContentsAnchors(document, entries);
        var title = TextParagraph.Create(options.Title, ParagraphRole.Title);
        var lines = entries.Select(entry => (Paragraph: Guid.NewGuid(), Link: Guid.NewGuid())).ToArray();
        var labels = new int[entries.Length];
        for (int attempt = 0; attempt < 8; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = ImmutableArray.CreateBuilder<TextParagraph>(entries.Length + 1);
            rows.Add(title);
            for (int index = 0; index < entries.Length; index++)
            {
                var entry = entries[index];
                string caption = new string('\u2002', Math.Clamp(entry.Level - 1, 0, 8) * 2) + entry.Title;
                rows.Add(new TextParagraph(lines[index].Paragraph,
                    [new TextRun(caption), new TextRun("\t" + labels[index].ToString(CultureInfo.InvariantCulture))])
                {
                    Links = [new ParagraphLink(lines[index].Link, 0, caption.Length, TextLinkKind.Bookmark, names[index])]
                });
            }
            var copy = anchored with
            {
                Paragraphs = rows.ToImmutable().AddRange(anchored.Paragraphs),
                Tables = [.. anchored.Tables.Select(table => table.ParentCellId is null && table.AfterParagraphId is null
                    ? table with { AfterParagraphId = rows[^1].Id } : table)]
            };
            var next = await LocateAsync(snapshot with { Document = copy }, entries, cancellationToken).ConfigureAwait(false);
            var actual = next.Entries.Select(entry => entry.PageLabel).ToArray();
            if (actual.SequenceEqual(labels))
            {
                var receipt = await DocumentStore.WriteCopyAsync(DocumentSession.FromDocument(copy), output, DocumentFormat.Docx,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return receipt with { Revision = snapshot.Revision };
            }
            labels = actual;
        }
        throw new InvalidOperationException("目录页码无法稳定，请调整目录或页幅后重试。");
    }

    private readonly record struct ReferenceAnchor(Guid Id, Guid ParagraphId, int Offset, bool ExistingBookmark);

    private static (TextDocument Document, string[] Names) MakeContentsAnchors(TextDocument document,
        ImmutableArray<WordOutlineEntry> entries, string? scope = null) =>
        MakeReferenceAnchors(document, entries.Select(entry => new ReferenceAnchor(entry.Id, entry.ParagraphId, entry.Offset,
            entry.Kind == WordOutlineEntryKind.Bookmark)).ToArray(), "_Toc", bookmark =>
                !bookmark.Name.Equals(scope, StringComparison.OrdinalIgnoreCase) && IsContentsAnchor(bookmark.Name));

    private static bool IsContentsAnchor(string name)
    {
        if (name.StartsWith("_Toc", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(name.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                name.Length == 37 && name[4] == '_' && Guid.TryParseExact(name.AsSpan(5), "N", out _);
        return name.StartsWith("Toc_", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(name.AsSpan(4), "N", out _);
    }

    private static (TextDocument Document, string[] Names) MakeReferenceAnchors(TextDocument document, ReferenceAnchor[] entries,
        string prefix, Func<ParagraphBookmark, bool>? reuse = null)
    {
        var originals = ParagraphsInReadingOrder(document).ToDictionary(paragraph => paragraph.Id);
        var byId = originals.Values.SelectMany(paragraph => paragraph.Bookmarks).ToDictionary(bookmark => bookmark.Id);
        var added = new Dictionary<(Guid Paragraph, int Offset), ParagraphBookmark>();
        var usedNames = byId.Values.Select(bookmark => bookmark.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] names = new string[entries.Length];
        for (int index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            if (entry.ExistingBookmark)
            {
                names[index] = byId[entry.Id].Name;
                continue;
            }
            if (originals[entry.ParagraphId].Bookmarks.FirstOrDefault(item => item.Start == entry.Offset && reuse?.Invoke(item) != false) is { } existing)
            {
                names[index] = existing.Name;
                continue;
            }
            if (added.TryGetValue((entry.ParagraphId, entry.Offset), out var samePosition))
            {
                names[index] = samePosition.Name;
                continue;
            }
            string name = $"{prefix}_{entry.Id:N}";
            while (!usedNames.Add(name)) name = $"{prefix}_{Guid.NewGuid():N}";
            added.Add((entry.ParagraphId, entry.Offset), new ParagraphBookmark(Guid.NewGuid(), name, entry.Offset));
            names[index] = name;
        }
        if (added.Count == 0) return (document, names);
        var lookup = added.ToLookup(item => item.Key.Paragraph, item => item.Value);
        return (TextNavigation.RewriteParagraphs(document, AddBookmark), names);

        TextParagraph AddBookmark(TextParagraph paragraph) => lookup.Contains(paragraph.Id)
            ? paragraph with { Bookmarks = paragraph.Bookmarks.AddRange(lookup[paragraph.Id]) } : paragraph;
    }

    private static WordOutlineEntry? PeekOrDefault(this Stack<WordOutlineEntry> items) => items.TryPeek(out var value) ? value : null;
}
