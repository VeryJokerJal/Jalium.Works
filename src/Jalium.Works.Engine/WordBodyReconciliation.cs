using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jalium.Works.Engine;

/// <summary>Replays body text changes over a newer, already accepted Word document.</summary>
internal static class WordBodyReconciliation
{
    internal static TextDocument Merge(TextDocument baseline, TextDocument draft, TextDocument head,
        CancellationToken token = default)
    {
        if (baseline.Id != draft.Id || baseline.Id != head.Id ||
            !baseline.Paragraphs.Select(item => item.Id).SequenceEqual(draft.Paragraphs.Select(item => item.Id)))
            throw Conflict("本机草稿调整了正文段落结构，需要核对后合并。");
        if (Unsupported(baseline) || Unsupported(draft) || Unsupported(head))
            throw Conflict("受保护或开启修订跟踪的文档需要核对后合并。");

        var incoming = ImmutableArray.CreateBuilder<TextRangeReplacement>();
        for (int index = 0; index < baseline.Paragraphs.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var original = baseline.Paragraphs[index];
            var changed = draft.Paragraphs[index];
            if (!ReferenceEquals(original, changed) && original.Text != changed.Text)
                incoming.AddRange(WordTextDifferences.Find(original.Id, original.Text, changed.Text));
            if (incoming.Count > ReplaceTextRanges.MaximumRanges)
                throw Conflict("此草稿的文字改动数量超出自动合并范围。");
        }

        var edits = incoming.ToImmutable();
        var changedIds = edits.Select(edit => edit.ParagraphId).ToHashSet();
        var expected = Apply(baseline, edits, token);
        if (!EqualModel(expected, NormalizeRuns(draft, changedIds)))
            throw Conflict("草稿包含格式、批注或其他结构变更，需要核对后合并。");

        var originals = baseline.Paragraphs.ToDictionary(item => item.Id);
        var drafts = draft.Paragraphs.ToDictionary(item => item.Id);
        var current = head.Paragraphs.ToDictionary(item => item.Id);
        bool layoutChanged = !baseline.Paragraphs.Select(item => item.Id).SequenceEqual(head.Paragraphs.Select(item => item.Id));
        var rebased = ImmutableArray.CreateBuilder<TextRangeReplacement>(edits.Length);
        foreach (var group in edits.GroupBy(edit => edit.ParagraphId))
        {
            token.ThrowIfCancellationRequested();
            var original = originals[group.Key];
            if (!current.TryGetValue(group.Key, out var latest))
                throw Conflict("另一位协作者移除了本机修改所在的段落。");
            if (layoutChanged && original.Text != latest.Text)
                throw Conflict("另一位协作者调整了相应段落的结构，需人工核对文字位置。");

            var beforeText = original.Text;
            var latestText = latest.Text;
            var concurrent = WordTextDifferences.Find(group.Key, beforeText, latestText);
            var remote = concurrent.Select(edit => (Edit: edit, Affected: Affected(edit, beforeText, latestText, concurrent.Length))).ToArray();
            var local = group.ToArray();
            string localText = drafts[group.Key].Text;
            foreach (var edit in local)
            {
                var affected = Affected(edit, beforeText, localText, local.Length);
                int displacement = 0;
                bool alreadyApplied = false;
                foreach (var (change, interval) in remote)
                {
                    if (change == edit && edit.Original.Length != 0)
                    {
                        alreadyApplied = true;
                        break;
                    }
                    if (Overlap(affected, interval))
                        throw Conflict("两位协作者修改了同一处文字，已保留本机草稿。");
                    if (End(change) <= edit.Start)
                        displacement += change.Replacement.Length - change.Original.Length;
                }
                if (!alreadyApplied) rebased.Add(edit with { Start = edit.Start + displacement });
            }
        }
        return Apply(head, rebased.ToImmutable(), token);
    }

    // A zero-width edit is attached to the following character. Inserts at the
    // end of a deleted range survive. Two inserts at the same position conflict.
    private static bool Overlap((int Start, int End) first, (int Start, int End) second)
    {
        if (first.Start == first.End)
            return second.Start == second.End ? first.Start == second.Start
                : first.Start >= second.Start && first.Start < second.End;
        if (second.Start == second.End)
            return second.Start >= first.Start && second.Start < first.End;
        return first.Start < second.End && second.Start < first.End;
    }

    private static (int Start, int End) Affected(TextRangeReplacement edit, string before, string after, int changes)
    {
        if (changes != 1) return (edit.Start, End(edit));
        int earliest = TextComments.EarliestEquivalentEdit(before, after, edit.Start, End(edit),
            edit.Start + edit.Replacement.Length);
        return (earliest, earliest < edit.Start && edit.Original.Length == 0 ? edit.Start + 1 : End(edit));
    }

    private static int End(TextRangeReplacement edit) => edit.Start + edit.Original.Length;

    private static bool Unsupported(TextDocument document) =>
        document.TrackTextRevisions || document.EditingProtection is { IsActive: true };

    private static TextDocument Apply(TextDocument document, ImmutableArray<TextRangeReplacement> edits, CancellationToken token)
    {
        if (edits.IsEmpty) return document;
        try
        {
            var changed = new ReplaceTextRanges(edits, "协作编辑", DateTimeOffset.UnixEpoch).ApplyForReconciliation(document);
            if (ReferenceEquals(changed, document)) return document;
            changed = NormalizeRuns(changed, edits.Select(edit => edit.ParagraphId).ToHashSet());
            changed = TextHeadingReferences.Refresh(TextTableFormulaCalculation.Refresh(changed, token), token);
            DocumentValidation.Validate(changed);
            return changed;
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw Conflict("文字改动跨越了需要单独核对的内容，已保留本机草稿。");
        }
    }

    private static TextDocument NormalizeRuns(TextDocument document, HashSet<Guid> changed) =>
        document with { Paragraphs = [.. document.Paragraphs.Select(item => changed.Contains(item.Id) ? JoinRuns(item) : item)] };

    private static TextParagraph JoinRuns(TextParagraph paragraph)
    {
        var runs = ImmutableArray.CreateBuilder<TextRun>();
        for (int index = 0; index < paragraph.Runs.Length; index++)
        {
            var run = paragraph.Runs[index];
            int end = index + 1;
            while (end < paragraph.Runs.Length && Plain(run) && Plain(paragraph.Runs[end]) &&
                   run.Format == paragraph.Runs[end].Format)
                end++;
            if (end == index + 1)
            {
                runs.Add(run);
                continue;
            }
            var text = new StringBuilder(run.Text);
            while (++index < end) text.Append(paragraph.Runs[index].Text);
            index--;
            runs.Add(run with { Text = text.ToString() });
        }
        return paragraph with { Runs = runs.ToImmutable() };

        static bool Plain(TextRun run) => run is { Picture: null, Equation: null, ContentControl: null };
    }

    internal static bool EqualModel(TextDocument first, TextDocument second) =>
        ReferenceEquals(first, second) || Hash(first).AsSpan().SequenceEqual(Hash(second));

    private static byte[] Hash(TextDocument model)
    {
        using var algorithm = SHA256.Create();
        using var output = new CryptoStream(Stream.Null, algorithm, CryptoStreamMode.Write);
        JsonSerializer.Serialize(output, (OfficeDocument)model, DocumentJson.Default.OfficeDocument);
        output.FlushFinalBlock();
        return algorithm.Hash!;
    }

    private static EditConflictException Conflict(string details) => new(details);
}
