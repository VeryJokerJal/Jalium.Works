using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>Changes a paragraph override, with Default clearing the explicit value.</summary>
public enum TextTypographyChange { Unchanged, Default, Enabled, Disabled }

/// <summary>Changes document-wide punctuation compression, with Default clearing the explicit value.</summary>
public enum TextPunctuationCompressionChange { Unchanged, Default, None, Punctuation, PunctuationAndKana }

/// <summary>Updates the selected body paragraphs and optional document-wide compression in one edit.</summary>
public sealed record SetTextEastAsianTypography(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<Guid> ParagraphIds,
    TextTypographyChange UseKinsoku = TextTypographyChange.Unchanged,
    TextTypographyChange SpaceLatin = TextTypographyChange.Unchanged,
    TextTypographyChange SpaceDigits = TextTypographyChange.Unchanged,
    TextPunctuationCompressionChange PunctuationCompression = TextPunctuationCompressionChange.Unchanged) : DocumentEdit
{
    private static readonly TextTypography DefaultTypography = new();

    public override ImmutableArray<Guid> Targets => ParagraphIds.IsDefault ? [] : ParagraphIds;

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new ArgumentException("东亚排版设置需要 Word 文档。", nameof(document));
        ValidateSetting(UseKinsoku, nameof(UseKinsoku));
        ValidateSetting(SpaceLatin, nameof(SpaceLatin));
        ValidateSetting(SpaceDigits, nameof(SpaceDigits));
        bool changesParagraphs = UseKinsoku != TextTypographyChange.Unchanged || SpaceLatin != TextTypographyChange.Unchanged ||
            SpaceDigits != TextTypographyChange.Unchanged;
        if (ParagraphIds.IsDefault || changesParagraphs && ParagraphIds.IsEmpty)
            throw new ArgumentException("修改段落排版需要指定正文段落。", nameof(ParagraphIds));

        TextPunctuationCompression? compression = PunctuationCompression switch
        {
            TextPunctuationCompressionChange.Unchanged => text.PunctuationCompression,
            TextPunctuationCompressionChange.Default => null,
            TextPunctuationCompressionChange.None => TextPunctuationCompression.None,
            TextPunctuationCompressionChange.Punctuation => TextPunctuationCompression.Punctuation,
            TextPunctuationCompressionChange.PunctuationAndKana => TextPunctuationCompression.PunctuationAndKana,
            _ => throw new ArgumentOutOfRangeException(nameof(PunctuationCompression), "标点压缩设置无效。")
        };

        var remaining = new HashSet<Guid>(ParagraphIds);
        if (remaining.Count != ParagraphIds.Length || remaining.Contains(Guid.Empty))
            throw new ArgumentException("正文段落标识必须有效且不能重复。", nameof(ParagraphIds));

        ImmutableArray<TextParagraph>.Builder? updated = null;
        for (int index = 0; index < text.Paragraphs.Length && remaining.Count > 0; index++)
        {
            var paragraph = text.Paragraphs[index];
            if (!remaining.Remove(paragraph.Id) || !changesParagraphs) continue;

            var current = paragraph.Typography ?? DefaultTypography;
            var next = current with
            {
                UseKinsoku = ApplySetting(UseKinsoku, current.UseKinsoku),
                SpaceLatin = ApplySetting(SpaceLatin, current.SpaceLatin),
                SpaceDigits = ApplySetting(SpaceDigits, current.SpaceDigits)
            };
            if (next == current) continue;
            updated ??= text.Paragraphs.ToBuilder();
            updated[index] = paragraph with { Typography = next == DefaultTypography ? null : next };
        }
        if (remaining.Count > 0)
            throw new EditConflictException("所选正文段落已不存在。");

        return updated is null && compression == text.PunctuationCompression ? text : text with
        {
            Paragraphs = updated?.MoveToImmutable() ?? text.Paragraphs,
            PunctuationCompression = compression
        };
    }

    private static void ValidateSetting(TextTypographyChange setting, string name)
    {
        if (!Enum.IsDefined(setting)) throw new ArgumentOutOfRangeException(name, "段落排版设置无效。");
    }

    private static bool? ApplySetting(TextTypographyChange setting, bool? current) => setting switch
    {
        TextTypographyChange.Default => null,
        TextTypographyChange.Enabled => true,
        TextTypographyChange.Disabled => false,
        _ => current
    };
}
