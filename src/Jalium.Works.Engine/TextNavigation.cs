using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum TextLinkKind { External, Bookmark }

public sealed record ParagraphLink(Guid Id, int Start, int Length, TextLinkKind Kind, string Target,
    string? ScreenTip = null, string? TargetAnchor = null);

/// <summary>A local file request that a host can open after the user follows a link.</summary>
public sealed record TextFileLinkTarget(string Path, string? Bookmark);

public sealed record ParagraphBookmark(Guid Id, string Name, int Start, int Length = 0)
{
    /// <summary>The endpoint in another paragraph. Length describes bookmarks contained in this paragraph.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextRangePoint? End { get; init; }

    /// <summary>The exact rectangle for a bookmark that selects table columns.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextBookmarkTableColumns? TableColumns { get; init; }
}

public sealed record SetParagraphNavigation(Guid ParagraphId, ImmutableArray<ParagraphLink> Links, ImmutableArray<ParagraphBookmark> Bookmarks)
    : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持正文导航。");
        var previous = TextNavigation.Story(text).FirstOrDefault(paragraph => paragraph.Id == ParagraphId)
            ?? throw new EditConflictException("此链接或书签所在的段落已经移除。");
        if (!Links.IsDefault && !Bookmarks.IsDefault && previous.Links.SequenceEqual(Links) && previous.Bookmarks.SequenceEqual(Bookmarks))
            return text;
        var updated = TextNavigation.RewriteParagraphs(text, paragraph => paragraph.Id == ParagraphId
            ? paragraph with { Links = Links, Bookmarks = Bookmarks } : paragraph);
        DocumentValidation.TextBody(updated.Paragraphs, updated.Tables, updated.Assets, updated.PagePictures);
        return updated;
    }
}

public static partial class TextNavigation
{
    internal const int MaximumPerParagraph = 1024;
    internal const int MaximumBookmarkCount = 8192;

    internal static ImmutableArray<TextRun> JoinPlainRuns(ImmutableArray<TextRun> runs)
    {
        ImmutableArray<TextRun>.Builder? joined = null;
        for (int index = 0; index < runs.Length; index++)
        {
            var run = runs[index];
            int end = index + 1;
            if (Plain(run))
                while (end < runs.Length && Plain(runs[end]) && run.Format == runs[end].Format) end++;
            if (end == index + 1)
            {
                joined?.Add(run);
                continue;
            }
            if (joined is null)
            {
                joined = ImmutableArray.CreateBuilder<TextRun>();
                for (int previous = 0; previous < index; previous++) joined.Add(runs[previous]);
            }
            var text = new StringBuilder(run.Text);
            while (++index < end) text.Append(runs[index].Text);
            index--;
            joined.Add(run with { Text = text.ToString() });
        }
        return joined?.ToImmutable() ?? runs;

        static bool Plain(TextRun run) => run is { Picture: null, Equation: null, ContentControl: null };
    }

    public static bool IsBookmarkName(string name)
        => name is { Length: >= 1 and <= 40 } && (char.IsLetter(name[0]) || name[0] == '_') &&
            name.All(character => char.IsLetterOrDigit(character) || character == '_');

    public static bool TryBrowserTarget(ParagraphLink link, out Uri? target)
    {
        target = null;
        if (link.Kind != TextLinkKind.External || !TryBrowserAddress(link.Target, out var address) || address is null)
            return false;
        target = address;
        if (!string.IsNullOrEmpty(link.TargetAnchor) && address.Scheme is "http" or "https")
            target = new UriBuilder(address) { Fragment = link.TargetAnchor }.Uri;
        return true;
    }

    /// <summary>Resolves local paths without opening files or making network requests.</summary>
    public static bool TryFileTarget(ParagraphLink link, string? sourcePath, out TextFileLinkTarget? target)
    {
        target = null;
        if (link.Kind != TextLinkKind.External || !ValidTarget(link.Kind, link.Target, link.TargetAnchor, link.ScreenTip))
            return false;
        int hash = link.Target.IndexOf('#');
        string address = hash < 0 ? link.Target : link.Target[..hash];
        string? bookmark = link.TargetAnchor ?? (hash < 0 ? null : Uri.UnescapeDataString(link.Target[(hash + 1)..]));
        if (address.Length == 0 || bookmark?.Any(char.IsControl) == true) return false;
        string path;
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile || uri.IsUnc || uri.Host.Length != 0 || !string.IsNullOrEmpty(uri.Query)) return false;
            path = uri.LocalPath;
        }
        else path = Uri.UnescapeDataString(address);
        path = path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        if (path.Any(char.IsControl) || path.StartsWith(new string(Path.DirectorySeparatorChar, 2), StringComparison.Ordinal))
            return false;
        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                if (Path.IsPathRooted(path) || sourcePath is null || !Path.IsPathFullyQualified(sourcePath)) return false;
                path = Path.Combine(Path.GetDirectoryName(sourcePath)!, path);
            }
            if (path.StartsWith(new string(Path.DirectorySeparatorChar, 2), StringComparison.Ordinal) ||
                path.AsSpan(OperatingSystem.IsWindows() ? 2 : 0).Contains(':'))
                return false;
            path = Path.GetFullPath(path);
            _ = DocumentStore.FormatForPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
        target = new(path, string.IsNullOrEmpty(bookmark) ? null : bookmark);
        return true;
    }

    internal static bool TryBrowserAddress(string text, out Uri? target)
    {
        target = null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var address) || !IsBrowserAddress(address))
            return false;
        target = address;
        return true;
    }

    internal static bool IsBrowserAddress(Uri address) => address.IsAbsoluteUri &&
        (address.Scheme is "http" or "https" ? address.Host.Length != 0 && address.UserInfo.Length == 0 : address.Scheme == "mailto");

    public static IEnumerable<(int Offset, TextRun Run, ParagraphLink? Link)> Segments(TextParagraph paragraph) => Segments(paragraph, []);

    internal static IEnumerable<(int Offset, TextRun Run, ParagraphLink? Link)> Segments(TextParagraph paragraph, IEnumerable<int> additionalCuts)
    {
        int offset = 0;
        var links = paragraph.Links.OrderBy(link => link.Start).ToArray();
        var cuts = links.SelectMany(link => new[] { link.Start, link.Start + link.Length })
            .Concat(paragraph.Bookmarks.SelectMany(bookmark => new[] { bookmark.Start, bookmark.Start + bookmark.Length }))
            .Concat(paragraph.PhoneticGuides.SelectMany(guide => new[] { guide.Start, guide.Start + guide.Length }))
            .Concat(TextFields.Visible(paragraph.Fields).SelectMany(field => new[] { field.Start, field.Start + field.Length }))
            .Concat(additionalCuts)
            .Distinct().Order().ToArray();
        int cut = 0, active = 0;
        foreach (var run in paragraph.Runs)
        {
            if (run.Picture is not null)
            {
                while (active < links.Length && links[active].Start + links[active].Length <= offset) active++;
                yield return (offset, run, active < links.Length && links[active].Start <= offset ? links[active] : null);
                continue;
            }
            int end = offset + run.Text.Length, beginning = offset;
            while (offset < end)
            {
                while (cut < cuts.Length && cuts[cut] <= offset) cut++;
                while (active < links.Length && links[active].Start + links[active].Length <= offset) active++;
                int next = cut < cuts.Length ? Math.Min(cuts[cut], end) : end;
                var link = active < links.Length && links[active].Start <= offset ? links[active] : null;
                yield return (offset, offset == beginning && next == end ? run : run with { Text = run.Text[(offset - beginning)..(next - beginning)] }, link);
                offset = next;
            }
        }
    }

    public static TextParagraph ReplaceRuns(TextParagraph paragraph, ImmutableArray<TextRun> runs)
    {
        var changed = paragraph with { Runs = runs };
        return paragraph.Links.IsEmpty && paragraph.Bookmarks.IsEmpty && paragraph.Fields.IsEmpty &&
            paragraph.PhoneticGuides.IsEmpty && !paragraph.Runs.Any(run => run.Picture is not null)
            ? changed : Remap(paragraph, changed, preservePictures: true, preserveFields: true);
    }

    internal static TextParagraph ReplaceRunsAt(TextParagraph paragraph, ImmutableArray<TextRun> runs, int start, int end, int newLength, bool preserveFields = false) =>
        Remap(paragraph, paragraph with { Runs = runs }, preservePictures: true, preserveFields: preserveFields,
            (start, end, start + newLength));

    internal static bool ValidTarget(TextLinkKind kind, string target, string? anchor, string? tip)
        => Enum.IsDefined(kind) && target is { Length: >= 1 and <= 4096 } && !target.Any(char.IsControl) &&
            (kind != TextLinkKind.Bookmark || IsBookmarkName(target) && anchor is null) &&
            (anchor is null || anchor.Length <= 255 && !anchor.Any(char.IsControl)) &&
            (tip is null || tip.Length <= 255 && !tip.Any(char.IsControl));

    internal static void Validate(TextParagraph paragraph, HashSet<Guid> ids, HashSet<string> bookmarkNames)
    {
        if (paragraph.Links.IsDefault || paragraph.Bookmarks.IsDefault ||
            paragraph.Links.Length > MaximumPerParagraph || paragraph.Bookmarks.Length > MaximumPerParagraph)
            throw new InvalidDataException("段落超链接或书签超出容量。");
        if (paragraph.Links.IsEmpty && paragraph.Bookmarks.IsEmpty) return;
        string text = paragraph.Text;
        int end = 0;
        foreach (var link in paragraph.Links.OrderBy(link => link?.Start))
        {
            if (link is null || link.Id == Guid.Empty || !ids.Add(link.Id) || link.Start < end ||
                link.Length <= 0 || !ValidSpan(text, link.Start, link.Length) ||
                !ValidTarget(link.Kind, link.Target, link.TargetAnchor, link.ScreenTip))
                throw new InvalidDataException("段落超链接的范围或目标无效。");
            end = link.Start + link.Length;
        }
        foreach (var bookmark in paragraph.Bookmarks)
        {
            if (bookmark is null || bookmark.Id == Guid.Empty || !ids.Add(bookmark.Id) ||
                !ValidSpan(text, bookmark.Start, bookmark.Length) || bookmark.End is not null && bookmark.Length != 0 ||
                !IsBookmarkName(bookmark.Name) ||
                !bookmarkNames.Add(bookmark.Name) || bookmarkNames.Count > MaximumBookmarkCount)
                throw new InvalidDataException("书签名称必须在文档中唯一，且书签起点必须位于有效的文字位置。");
        }
    }

    internal static bool ValidSpan(string text, int start, int length)
        => start >= 0 && length >= 0 && start <= text.Length - length && Boundary(text, start) && Boundary(text, start + length);

    internal static bool Boundary(string text, int offset)
        => offset == 0 || offset == text.Length || !char.IsLowSurrogate(text[offset]);

    internal static ImmutableArray<TextParagraph> Preserve(ImmutableArray<TextParagraph> previous, ImmutableArray<TextParagraph> replacement,
        bool useSuppliedPictures, bool useSuppliedFields, bool useSuppliedNavigation)
    {
        if (replacement.IsDefaultOrEmpty)
            return replacement;
        var prior = previous.Where(paragraph => !useSuppliedNavigation && (!paragraph.Links.IsEmpty ||
                !paragraph.Bookmarks.IsEmpty || !paragraph.PhoneticGuides.IsEmpty) ||
                !useSuppliedFields && !paragraph.Fields.IsEmpty ||
                !useSuppliedPictures && paragraph.Runs.Any(run => run.Picture is not null))
            .ToDictionary(paragraph => paragraph.Id);
        if (prior.Count == 0)
            return replacement;
        var updated = replacement.ToBuilder();
        for (int index = 0; index < updated.Count; index++)
            if (updated[index] is { } next && prior.TryGetValue(next.Id, out var old) && !next.Runs.IsDefault &&
                !next.Runs.Any(run => run?.Text is null))
                updated[index] = Remap(old, next, preservePictures: !useSuppliedPictures, preserveFields: !useSuppliedFields,
                    preserveNavigation: !useSuppliedNavigation);
        return updated.ToImmutable();
    }

    private static TextParagraph Remap(TextParagraph old, TextParagraph next, bool preservePictures, bool preserveFields,
        (int Start, int OldEnd, int NewEnd)? exactRange = null, bool preserveNavigation = true)
    {
        bool keepLinks = preserveNavigation && !next.Links.IsDefault && (next.Links.IsEmpty || next.Links.SequenceEqual(old.Links));
        bool keepBookmarks = preserveNavigation && !next.Bookmarks.IsDefault && (next.Bookmarks.IsEmpty || next.Bookmarks.SequenceEqual(old.Bookmarks));
        string before = old.Text, after = next.Text;
        var (start, oldEnd, newEnd) = exactRange ?? ChangedRange(before, after);
        if (preserveNavigation && !old.PhoneticGuides.IsEmpty && !next.PhoneticGuides.IsDefault &&
            (next.PhoneticGuides.IsEmpty || next.PhoneticGuides.SequenceEqual(old.PhoneticGuides)))
            next = next with { PhoneticGuides = before == after ? old.PhoneticGuides :
                TextPhoneticGuides.Remap(old.PhoneticGuides, after, start, oldEnd, newEnd) };
        if (preservePictures)
            next = TextPictures.Reposition(old, next, start, oldEnd, newEnd);
        if (preserveFields && !next.Fields.IsDefault && (next.Fields.IsEmpty || next.Fields.SequenceEqual(old.Fields)))
            next = next with { Fields = before == after ? old.Fields : TextFields.Remap(old.Fields, start, oldEnd, newEnd) };
        if (!keepLinks && !keepBookmarks)
            return next;
        if (before == after)
            return next with { Links = keepLinks ? old.Links : next.Links, Bookmarks = keepBookmarks ? old.Bookmarks : next.Bookmarks };
        int delta = newEnd - oldEnd;
        var links = next.Links;
        if (keepLinks)
        {
            links = old.Links.Select(link =>
            {
                var span = Locate(link.Start, link.Length);
                return link with { Start = span.Start, Length = span.Length };
            }).Where(link => link.Length > 0).ToImmutableArray();
        }
        var bookmarks = next.Bookmarks;
        if (keepBookmarks)
        {
            bookmarks = old.Bookmarks.Select(bookmark =>
            {
                if (bookmark.End is null && TextHeadingReferences.IsHeadingBookmark(bookmark.Name) && old.Id == next.Id)
                    return bookmark with { Start = 0, Length = after.Length };
                var span = Locate(bookmark.Start, bookmark.Length);
                return bookmark with { Start = span.Start, Length = span.Length };
            }).ToImmutableArray();
        }
        return next with { Links = links, Bookmarks = bookmarks };

        (int Start, int Length) Locate(int position, int length)
        {
            int end = position + length;
            if (oldEnd <= position) return (position + delta, length);
            if (start >= end) return (position, length);
            if (position == start && end == oldEnd) return (start, newEnd - start);
            if (position >= start && end <= oldEnd) return (start, 0);
            int first = position <= start ? position : newEnd;
            int last = end >= oldEnd ? end + delta : start;
            return (first, Math.Max(0, last - first));
        }
    }

    internal static (int Start, int OldEnd, int NewEnd) ChangedRange(string before, string after)
    {
        int start = 0, oldEnd = before.Length, newEnd = after.Length;
        while (start < Math.Min(oldEnd, newEnd) && before[start] == after[start]) start++;
        if (!Boundary(before, start) || !Boundary(after, start)) start--;
        while (oldEnd > start && newEnd > start && before[oldEnd - 1] == after[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }
        if (!Boundary(before, oldEnd) || !Boundary(after, newEnd))
        {
            oldEnd++;
            newEnd++;
        }
        return (start, oldEnd, newEnd);
    }
}
