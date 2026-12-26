using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public enum TextPhoneticAlignment { Center, Left, Right, DistributeLetter, DistributeSpace }

/// <summary>A reading above a range of source characters in one paragraph. Offsets use UTF-16 and sizes use points.</summary>
public sealed record TextPhoneticGuide(int Start, int Length, string Reading, string Language = "zh-CN",
    double PointSize = 6, TextPhoneticAlignment Alignment = TextPhoneticAlignment.Center)
{
    public double? Raise { get; init; }
    public double? BasePointSize { get; init; }
}

/// <summary>Replaces a paragraph's ordered set of phonetic guides in one undoable edit.</summary>
public sealed record SetParagraphPhoneticGuides(Guid ParagraphId, ImmutableArray<TextPhoneticGuide> Guides) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持拼音指南。");
        var paragraph = TextNavigation.Story(text).FirstOrDefault(item => item.Id == ParagraphId)
            ?? throw new EditConflictException("注音所在的段落已移除。");
        if (Guides.IsDefault) throw new InvalidDataException("请指定注音列表，清空读音时请提供空列表。");
        if (paragraph.PhoneticGuides.SequenceEqual(Guides)) return text;
        if (text.TrackTextRevisions)
            throw new InvalidOperationException("当前不支持跟踪注音修改，请先关闭修订。");
        var updated = paragraph with { PhoneticGuides = Guides };
        TextPhoneticGuides.Validate(updated);
        return TextNavigation.RewriteParagraphs(text, item => item.Id == ParagraphId ? updated : item);
    }
}

internal static class TextPhoneticGuides
{
    internal const int MaximumPerParagraph = 2048;
    internal const int MaximumReadingLength = 256;
    internal const int MaximumBaseLength = 128;

    internal static void Validate(TextParagraph paragraph)
    {
        var guides = paragraph.PhoneticGuides;
        if (guides.IsDefault || guides.Length > MaximumPerParagraph)
            throw new InvalidDataException("段落内的注音数量超出限制。");
        if (guides.IsEmpty) return;

        string source = paragraph.Text;
        var boundaries = StringInfo.ParseCombiningCharacters(source);
        int end = 0;
        foreach (var guide in guides)
        {
            if (guide is null || guide.Start < end || !Valid(guide, source, boundaries))
                throw new InvalidDataException("请为同一段落内互不重叠的完整文字设置有效读音、语言、字号和对齐方式。");
            end = guide.Start + guide.Length;
            if (CrossesBoundary(paragraph, guide))
                throw new InvalidDataException("注音不能覆盖域或跨越链接边界。");
        }
    }

    private static bool CrossesBoundary(TextParagraph paragraph, TextPhoneticGuide guide)
    {
        int end = guide.Start + guide.Length;
        return paragraph.Fields.Any(field => field.Start < end && field.Start + field.Length > guide.Start) ||
            paragraph.Links.Any(link => (link.Start > guide.Start && link.Start < end) ||
                (link.Start + link.Length > guide.Start && link.Start + link.Length < end));
    }

    internal static TextParagraph Import(TextParagraph paragraph, List<TextPhoneticGuide> guides, Action loss)
    {
        string source = paragraph.Text;
        var boundaries = StringInfo.ParseCombiningCharacters(source);
        var valid = ImmutableArray.CreateBuilder<TextPhoneticGuide>();
        int end = 0;
        foreach (var guide in guides)
        {
            if (valid.Count == MaximumPerParagraph || guide.Start < end || !Valid(guide, source, boundaries) || CrossesBoundary(paragraph, guide))
            {
                loss();
                continue;
            }
            valid.Add(guide);
            end = guide.Start + guide.Length;
        }
        return paragraph with { PhoneticGuides = valid.ToImmutable() };
    }

    internal static bool Valid(TextPhoneticGuide guide, string source, int[] boundaries)
    {
        if (guide.Start < 0 || guide.Length is < 1 or > MaximumBaseLength || guide.Start > source.Length - guide.Length ||
            string.IsNullOrWhiteSpace(guide.Reading) || !TextProofing.ValidText(guide.Reading, MaximumReadingLength) ||
            !TextProofing.ValidLanguage(guide.Language) || !Enum.IsDefined(guide.Alignment) ||
            !HalfPoints(guide.PointSize, 1, 200) ||
            guide.BasePointSize is { } size && !HalfPoints(size, 1, 400) ||
            guide.Raise is { } raise && !HalfPoints(raise, 0, 400)) return false;
        int last = guide.Start + guide.Length;
        if (Array.BinarySearch(boundaries, guide.Start) < 0 || last != source.Length && Array.BinarySearch(boundaries, last) < 0)
            return false;
        var basis = source.Substring(guide.Start, guide.Length);
        return !string.IsNullOrWhiteSpace(basis) && TextProofing.ValidText(basis, MaximumBaseLength) &&
            !basis.AsSpan().ContainsAny('\u2028', '\u2029') && !guide.Reading.AsSpan().ContainsAny('\u2028', '\u2029');

        static bool HalfPoints(double number, int minimum, int maximum) =>
            number >= minimum && number <= maximum && number * 2 == Math.Truncate(number * 2);
    }

    // A guide refers to its original base text. An edit inside that text invalidates just its reading.
    internal static ImmutableArray<TextPhoneticGuide> Remap(ImmutableArray<TextPhoneticGuide> guides, string after,
        int start, int oldEnd, int newEnd)
    {
        if (guides.IsDefaultOrEmpty) return [];
        var result = ImmutableArray.CreateBuilder<TextPhoneticGuide>();
        var boundaries = StringInfo.ParseCombiningCharacters(after);
        foreach (var guide in guides)
        {
            var moved = guide.Start + guide.Length <= start ? guide :
                guide.Start >= oldEnd ? guide with { Start = guide.Start + (newEnd - oldEnd) } : null;
            if (moved is not null && Valid(moved, after, boundaries)) result.Add(moved);
        }
        return guides.SequenceEqual(result) ? guides : result.ToImmutable();
    }

    internal static ImmutableArray<TextPhoneticGuide> Slice(TextParagraph paragraph, int start, int end) =>
        paragraph.PhoneticGuides.IsEmpty ? [] : [.. paragraph.PhoneticGuides
            .Where(guide => guide.Start >= start && guide.Start + guide.Length <= end)
            .Select(guide => guide with { Start = guide.Start - start })];
}
