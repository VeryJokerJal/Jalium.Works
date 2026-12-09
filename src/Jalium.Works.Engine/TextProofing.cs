using System.Collections.Immutable;
using System.Globalization;
using System.Xml;

namespace Jalium.Works.Engine;

public enum TextProofingKind { Spelling, Grammar, AutoCorrection, Synonym }

/// <summary>Language tags use IETF language-tag syntax. Null uses the document language or detection.</summary>
public sealed record TextParagraphProofing(string? Language = null, bool Disabled = false);

public sealed record TextProofingTerm(string Language, string Word);
public sealed record TextProofingRule(string Language, string RuleId);

public sealed record TextProofingSettings(string? DefaultLanguage = null, bool Enabled = true)
{
    public ImmutableArray<TextProofingTerm> IgnoredWords { get; init; } = [];
    public ImmutableArray<TextProofingTerm> DictionaryWords { get; init; } = [];
    public ImmutableArray<TextProofingRule> IgnoredRules { get; init; } = [];
}

/// <summary>A range-bound proposal against a single immutable document revision. Offsets use UTF-16.</summary>
public sealed record TextProofingSuggestion(Guid DocumentId, long Revision, Guid ParagraphId, int Start,
    string OriginalText, string Language, TextProofingKind Kind, string RuleId, string Explanation,
    ImmutableArray<string> Replacements);

public sealed record SetTextProofingSettings(TextProofingSettings? Settings) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持校对设置。");
        TextProofing.Validate(Settings);
        return text.Proofing == Settings ? text : text with { Proofing = Settings };
    }
}

public sealed record SetParagraphProofing(Guid ParagraphId, TextParagraphProofing? Settings) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持校对设置。");
        TextProofing.Validate(Settings);
        var paragraph = TextProofing.Find(text, ParagraphId);
        if (paragraph.Proofing == Settings) return text;
        var updated = paragraph with { Proofing = Settings };
        int body = text.Paragraphs.IndexOf(paragraph);
        if (body >= 0) return text with { Paragraphs = text.Paragraphs.SetItem(body, updated) };
        return text with
        {
            Tables = text.Tables.Select(table => table with { Rows = table.Rows.Select(row => row with
            {
                Cells = row.Cells.Select(cell => cell.Paragraphs.Contains(paragraph) ? cell with
                    { Paragraphs = cell.Paragraphs.Replace(paragraph, updated) } : cell).ToImmutableArray()
            }).ToImmutableArray() }).ToImmutableArray()
        };
    }
}

public sealed record ApplyTextProofingSuggestion(TextProofingSuggestion Suggestion, int ReplacementIndex,
    string Author, DateTimeOffset At, Guid ChangeId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [Suggestion.ParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持校对建议。");
        TextProofing.ValidateSuggestion(Suggestion);
        if ((uint)ReplacementIndex >= (uint)Suggestion.Replacements.Length)
            throw new InvalidDataException("请选择有效的校对替换项。");
        var paragraph = TextProofing.Find(text, Suggestion.ParagraphId);
        string original = paragraph.Text;
        int start = Suggestion.Start, length = Suggestion.OriginalText.Length, end = start + length;
        if (!TextComments.ValidRange(original, start, length) || !original.AsSpan(start, length).SequenceEqual(Suggestion.OriginalText) ||
            !TextProofing.IsGraphemeRange(original, start, end))
            throw new EditConflictException("校对建议对应的原文已变化。请重新检查。");
        if (text.Proofing?.Enabled == false || paragraph.Proofing?.Disabled == true ||
            !TextProofing.IsPlainRange(paragraph, start, end))
            throw new InvalidOperationException("该段落或范围的文字无法应用校对替换。");
        string replacement = Suggestion.Replacements[ReplacementIndex];
        if (replacement == Suggestion.OriginalText) return text;

        var pieces = TextRevisions.Slice(paragraph.Runs, start, length);
        if (pieces.Any(run => run.Format != pieces[0].Format))
            throw new InvalidOperationException("建议跨越不同的字符格式。请在正文中编辑这段文字。");
        ImmutableArray<TextRun> runs = replacement.Length == 0 ? [] : [new(replacement, pieces[0].Format)];
        var edit = new ReviseText(paragraph.Id, start, length, runs, Author, At, ChangeId) { RespectTracking = true };
        var updated = (TextDocument)edit.ApplyChecked(text);
        return TextProofing.PreserveCommentEndpoints(text, updated, paragraph.Id, start, end, start + replacement.Length);
    }
}

internal static class TextProofing
{
    internal const int MaximumWord = 256;
    internal const int MaximumRange = 2_048;
    internal const int MaximumTerms = 4_096;

    internal static void Validate(TextParagraphProofing? options)
    {
        if (options?.Language is { } language && !ValidLanguage(language)) Invalid();
    }

    internal static void Validate(TextProofingSettings? options)
    {
        if (options is null) return;
        if (options.DefaultLanguage is { } language && !ValidLanguage(language)) Invalid();
        ValidateTerms(options.IgnoredWords);
        ValidateTerms(options.DictionaryWords);
        if (options.IgnoredRules.IsDefault || options.IgnoredRules.Length > MaximumTerms ||
            options.IgnoredRules.Any(rule => rule is null || !ValidLanguage(rule.Language) || !ValidRule(rule.RuleId))) Invalid();
    }

    internal static void ValidateTerms(ImmutableArray<TextProofingTerm> words)
    {
        if (words.IsDefault || words.Length > MaximumTerms || words.Any(word => word is null || !ValidLanguage(word.Language) ||
            string.IsNullOrWhiteSpace(word.Word) || !ValidText(word.Word, MaximumWord) || word.Word.Any(char.IsWhiteSpace))) Invalid();
    }

    internal static bool ValidLanguage(string? language)
    {
        if (language is not { Length: >= 2 and <= 63 }) return false;
        int start = 0;
        foreach (var part in language.Split('-'))
        {
            if (part.Length is < 1 or > 8 || part.Any(character => !char.IsAsciiLetter(character) &&
                (start == 0 || !char.IsAsciiDigit(character)))) return false;
            start += part.Length;
        }
        return true;
    }

    internal static bool ValidRule(string? rule) => rule is { Length: >= 1 and <= 128 } &&
        rule.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    internal static bool ValidText(string? value, int maximum)
    {
        if (value is null || value.Length > maximum || value.Contains('\uFFFC') || value.Any(char.IsControl)) return false;
        try { XmlConvert.VerifyXmlChars(value); return true; }
        catch (XmlException) { return false; }
    }

    internal static void ValidateSuggestion(TextProofingSuggestion suggestion)
    {
        if (suggestion is null || suggestion.DocumentId == Guid.Empty || suggestion.ParagraphId == Guid.Empty || suggestion.Revision < 0 ||
            suggestion.Start < 0 || string.IsNullOrEmpty(suggestion.OriginalText) || !ValidText(suggestion.OriginalText, MaximumRange) ||
            !ValidLanguage(suggestion.Language) || !Enum.IsDefined(suggestion.Kind) || !ValidRule(suggestion.RuleId) ||
            string.IsNullOrWhiteSpace(suggestion.Explanation) || !ValidText(suggestion.Explanation, MaximumRange) ||
            suggestion.Replacements.IsDefaultOrEmpty || suggestion.Replacements.Length > 12 ||
            suggestion.Replacements.Any(replacement => !ValidText(replacement, MaximumRange))) Invalid();
    }

    internal static void ValidateRevision(DocumentSnapshot snapshot, DocumentEdit edit)
    {
        if (edit is EditBatch batch)
        {
            if (batch.Edits.Length > 1 && batch.Edits.Any(HasSuggestion))
                throw new InvalidOperationException("请将应用校对建议作为独立编辑命令提交。");
            foreach (var item in batch.Edits) ValidateRevision(snapshot, item);
        }
        else if (edit is ApplyTextProofingSuggestion proposal && (proposal.Suggestion is not { } suggestion ||
            snapshot.Document.Id != suggestion.DocumentId || snapshot.Revision != suggestion.Revision))
            throw new EditConflictException("校对建议已经过期。请重新检查当前文档。");

        static bool HasSuggestion(DocumentEdit candidate) => candidate is ApplyTextProofingSuggestion ||
            candidate is EditBatch group && group.Edits.Any(HasSuggestion);
    }

    internal static TextParagraph Find(TextDocument document, Guid id) => TextComments.Paragraphs(document)
        .FirstOrDefault(paragraph => paragraph.Id == id) ?? throw new InvalidDataException("校对段落已不存在。");

    internal static bool IsGraphemeRange(string text, int start, int end)
    {
        var indices = StringInfo.ParseCombiningCharacters(text);
        return (start == text.Length || Array.BinarySearch(indices, start) >= 0) &&
            (end == text.Length || Array.BinarySearch(indices, end) >= 0);
    }

    internal static bool IsPlainRange(TextParagraph paragraph, int start, int end) =>
        !TextFields.Visible(paragraph.Fields).Any(field => field.Start < end && start < field.Start + field.Length) &&
        !TextNavigation.Segments(paragraph).Any(segment => segment.Offset >= start && segment.Offset < end &&
            (segment.Run.Picture is not null || segment.Run.Equation is not null || segment.Run.ContentControl is not null));

    internal static TextDocument PreserveCommentEndpoints(TextDocument source, TextDocument updated, Guid paragraph, int start, int end, int newEnd)
    {
        if (source.CommentThreads.IsEmpty) return updated;
        int delta = newEnd - end;
        var story = new TextCommentStory(source);
        var threads = source.CommentThreads.Select(thread =>
        {
            var anchor = thread.Anchor;
            if (story.Segment(anchor, paragraph) is not { } segment) return thread;
            var mappedStart = Move(anchor.StartPoint, isEnd: false);
            var mappedEnd = anchor.IsPoint ? mappedStart : Move(anchor.EndPoint, isEnd: true);
            bool edited = segment.Start < end && segment.Start + segment.Length > start;
            return thread with
            {
                Anchor = anchor.WithRange(mappedStart, mappedEnd) with { State = edited ? TextCommentAnchorState.Edited : anchor.State }
            };
        }).ToImmutableArray();
        return TextComments.With(updated, threads);

        TextRangePoint Move(TextRangePoint point, bool isEnd)
        {
            if (point.ParagraphId != paragraph || point.Offset <= start) return point;
            int offset = point.Offset >= end ? point.Offset + delta : isEnd ? newEnd : start;
            return point with { Offset = offset };
        }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Invalid() => throw new InvalidDataException("校对语言、词典、规则或建议内容无效，或已超出容量。");
}
