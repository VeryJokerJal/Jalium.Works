using System.Collections.Immutable;
using System.Text;
using System.Xml;

namespace Jalium.Works.Engine;

internal sealed record WordPackageLayout(ImmutableDictionary<Guid, int> TextParagraphs);

internal sealed record WordBodySave(ImmutableArray<WordParagraphTextChange> Paragraphs)
{
    internal static WordBodySave? ForChanges(TextDocument before, TextDocument after, WordPackageLayout layout)
    {
        // Body edits can rebuild collections while rebasing their anchors, even when the values stay the same.
        if (before.Paragraphs.Length != after.Paragraphs.Length || after with
            {
                Paragraphs = before.Paragraphs,
                Tables = ReuseUnchanged(before.Tables, after.Tables),
                Figures = ReuseUnchanged(before.Figures, after.Figures),
                SectionBreaks = ReuseUnchanged(before.SectionBreaks, after.SectionBreaks),
                Notes = ReuseUnchanged(before.Notes, after.Notes),
                Revisions = ReuseUnchanged(before.Revisions, after.Revisions),
                CommentThreads = ReuseUnchanged(before.CommentThreads, after.CommentThreads),
                EditableRanges = ReuseUnchanged(before.EditableRanges, after.EditableRanges)
            } != before)
            return null;
        var changes = ImmutableArray.CreateBuilder<WordParagraphTextChange>();
        for (int index = 0; index < before.Paragraphs.Length; index++)
        {
            var previous = before.Paragraphs[index];
            var current = after.Paragraphs[index];
            if (current == previous) continue;
            if (current with
                {
                    Runs = previous.Runs,
                    Links = ReuseUnchanged(previous.Links, current.Links),
                    Bookmarks = ReuseUnchanged(previous.Bookmarks, current.Bookmarks),
                    Fields = ReuseUnchanged(previous.Fields, current.Fields)
                } != previous)
                return null;
            if (current.Runs.AsSpan().SequenceEqual(previous.Runs.AsSpan())) continue;
            if (!layout.TextParagraphs.TryGetValue(previous.Id, out int position)) return null;
            var baseline = GroupText(previous.Runs);
            var edited = GroupText(current.Runs);
            if (baseline.IsEmpty || baseline.Length != edited.Length ||
                !baseline.Select(group => group.Format).SequenceEqual(edited.Select(group => group.Format)))
                return null;
            if (!baseline.SequenceEqual(edited)) changes.Add(new(position, baseline, edited));
        }
        return new(changes.ToImmutable());
    }

    private static ImmutableArray<T> ReuseUnchanged<T>(ImmutableArray<T> original, ImmutableArray<T> edited) where T : IEquatable<T> =>
        original == edited || original.AsSpan().SequenceEqual(edited.AsSpan()) ? original : edited;

    internal static ImmutableArray<WordTextGroup> GroupText(ImmutableArray<TextRun> runs)
    {
        var groups = ImmutableArray.CreateBuilder<WordTextGroup>();
        var text = new StringBuilder();
        TextFormat? format = null;
        foreach (var run in runs)
        {
            if (run.Picture is not null || run.Equation is not null || run.ContentControl is not null ||
                run.Text.IndexOfAny(['\t', '\r', '\n', TextParagraphPagination.PageBreak, TextColumnLayout.Break]) >= 0)
                return [];
            try { XmlConvert.VerifyXmlChars(run.Text); }
            catch (XmlException) { return []; }
            if (run.Text.Length == 0) continue;
            if (format != run.Format && format is not null)
            {
                groups.Add(new(format, text.ToString()));
                text.Clear();
            }
            format = run.Format;
            text.Append(run.Text);
        }
        if (format is not null) groups.Add(new(format, text.ToString()));
        return groups.ToImmutable();
    }
}

internal sealed record WordParagraphTextChange(int Position,
    ImmutableArray<WordTextGroup> Before, ImmutableArray<WordTextGroup> After);

internal sealed record WordTextGroup(TextFormat Format, string Text);
