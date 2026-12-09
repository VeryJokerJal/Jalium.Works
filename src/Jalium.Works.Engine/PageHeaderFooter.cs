using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum RunningField { Text, PageNumber, PageCount }
public readonly record struct RunningTextPart(RunningField Kind, string? Literal = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextFormat? Format { get; init; }
}

/// <summary>One editable paragraph in a header or footer, including its inline fields and paragraph formatting.</summary>
public sealed record RunningTextParagraph(ImmutableArray<RunningTextPart> Parts, ParagraphAlignment? Alignment = null,
    string? StyleId = null, TextParagraphLayout? Layout = null);

public sealed record RunningPageText(string Template, ParagraphAlignment Alignment = ParagraphAlignment.Left)
{
    public const int MaximumLength = 4_096;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<RunningTextParagraph> FormattedParagraphs { get; init; }

    /// <summary>Creates running content with separate paragraphs and the legacy field template.</summary>
    public static RunningPageText FromParagraphs(ImmutableArray<RunningTextParagraph> paragraphs)
    {
        if (paragraphs.IsDefaultOrEmpty || !ValidParagraphs(paragraphs))
            throw new ArgumentException("页眉页脚的段落、字段或字符格式无效。", nameof(paragraphs));
        var template = ParagraphTemplate(paragraphs);
        return new(template, LegacyAlignment(paragraphs[0]))
        {
            FormattedParagraphs = paragraphs
        };
    }

    internal static RunningPageText FromNativeParagraphs(ImmutableArray<RunningTextParagraph> paragraphs)
    {
        var content = FromParagraphs(paragraphs);
        return paragraphs is [{ StyleId: null, Layout: null } single] && single.Alignment != ParagraphAlignment.Justify &&
            single.Parts.All(part => part.Format is null) ? new(content.Template, content.Alignment) : content;
    }

    internal static RunningField? NativeNumberField(string code)
    {
        var tokens = TextFields.InstructionTokens(code);
        if (!(tokens.Count == 1 || tokens.Count == 3 && tokens[1] == @"\*" &&
                tokens[2].Equals("MERGEFORMAT", StringComparison.OrdinalIgnoreCase))) return null;
        return tokens[0].ToUpperInvariant() switch
        {
            "PAGE" => RunningField.PageNumber,
            "NUMPAGES" => RunningField.PageCount,
            _ => null
        };
    }

    internal ImmutableArray<RunningTextParagraph> ParagraphsForEditing()
    {
        if (!HasFormattedParagraphs) return [new(GetParts(), Alignment)];
        return Alignment == LegacyAlignment(FormattedParagraphs[0]) ? FormattedParagraphs :
            [.. FormattedParagraphs.Select(paragraph => paragraph with { Alignment = Alignment })];
    }

    private static ParagraphAlignment LegacyAlignment(RunningTextParagraph paragraph) =>
        paragraph.Alignment is ParagraphAlignment.Center or ParagraphAlignment.Right ? paragraph.Alignment.Value : ParagraphAlignment.Left;

    internal bool HasFormattedParagraphs => !FormattedParagraphs.IsDefaultOrEmpty &&
        Template == ParagraphTemplate(FormattedParagraphs);

    internal static string PartTemplate(RunningTextPart part) => part.Kind switch
    {
        RunningField.PageNumber => "{PAGE}",
        RunningField.PageCount => "{NUMPAGES}",
        _ => Escape(part.Literal ?? "")
    };

    internal static string ParagraphTemplate(ImmutableArray<RunningTextParagraph> paragraphs) =>
        string.Join('\n', paragraphs.Select(paragraph => string.Concat(paragraph.Parts.Select(PartTemplate))));

    internal static bool ValidParagraphs(ImmutableArray<RunningTextParagraph> paragraphs)
    {
        if (paragraphs.IsDefault) return true;
        int length = paragraphs.Length - 1;
        if (length is < 0 or > MaximumLength) return false;
        foreach (var paragraph in paragraphs)
        {
            if (paragraph is null || paragraph.Alignment is { } alignment && !Enum.IsDefined(alignment) ||
                paragraph.StyleId is { } style && !TextStyleResolver.ValidId(style) ||
                paragraph.Layout?.IsValid == false || paragraph.Parts.IsDefault || paragraph.Parts.Length > MaximumLength) return false;
            foreach (var part in paragraph.Parts)
            {
                if (!Enum.IsDefined(part.Kind) || part.Format is { } format && !DocumentValidation.ValidTextRunFormat(format)) return false;
                if (part.Kind == RunningField.Text)
                {
                    if (part.Literal is not { } literal || literal.Length > MaximumLength) return false;
                    length += literal.Length + literal.Count(c => c is '{' or '}');
                }
                else
                {
                    if (part.Literal is not null) return false;
                    length += part.Kind == RunningField.PageNumber ? 6 : 10;
                }
                if (length > MaximumLength) return false;
            }
        }
        return true;
    }

    internal RunningPageText ReplaceFormattedText(IEnumerable<(int Start, int Length, string Replacement)> edits)
    {
        var source = ParagraphsForEditing();
        var formats = new TextFormat?[Template.Length];
        var boundaries = new Dictionary<int, RunningTextParagraph>();
        int at = 0;
        for (int index = 0; index < source.Length; index++)
        {
            var paragraph = source[index];
            if (index > 0) boundaries.Add(at++, paragraph);
            foreach (var part in paragraph.Parts)
            {
                int length = PartTemplate(part).Length;
                formats.AsSpan(at, length).Fill(part.Format);
                at += length;
            }
        }
        var paragraphs = ImmutableArray.CreateBuilder<RunningTextParagraph>();
        var content = new StringBuilder();
        var style = new List<TextFormat?>();
        var current = source[0];
        int copied = 0;
        foreach (var edit in edits)
        {
            CopyUntil(edit.Start);
            var inserted = edit.Start < formats.Length ? formats[edit.Start] : formats.LastOrDefault();
            foreach (char ch in edit.Replacement)
            {
                if (ch == '\n') FinishParagraph();
                else { content.Append(ch); style.Add(inserted); }
            }
            copied = edit.Start + edit.Length;
        }
        CopyUntil(Template.Length);
        FinishParagraph();
        return FromParagraphs(paragraphs.ToImmutable());

        void CopyUntil(int end)
        {
            for (; copied < end; copied++)
            {
                if (boundaries.TryGetValue(copied, out var paragraph))
                {
                    FinishParagraph();
                    current = paragraph;
                }
                else { content.Append(Template[copied]); style.Add(formats[copied]); }
            }
        }

        void FinishParagraph()
        {
            paragraphs.Add(current with { Parts = Parse(content.ToString(), style) });
            content.Clear();
            style.Clear();
        }
    }

    public ImmutableArray<RunningTextPart> GetParts() => Parse(Template);

    internal static ImmutableArray<RunningTextPart> Parse(string template, IReadOnlyList<TextFormat?>? formats = null)
    {
        var parts = ImmutableArray.CreateBuilder<RunningTextPart>();
        var text = new StringBuilder();
        TextFormat? format = null;
        for (int index = 0; index < template.Length; index++)
        {
            var nextFormat = formats?[index];
            if (nextFormat != format)
            {
                FlushText();
                format = nextFormat;
            }
            char current = template[index];
            if (current is '{' or '}' && index + 1 < template.Length && template[index + 1] == current)
            {
                text.Append(current);
                index++;
                continue;
            }
            var remaining = template.AsSpan(index);
            if (current == '{' && remaining.StartsWith("{PAGE}", StringComparison.OrdinalIgnoreCase))
            {
                FlushText();
                parts.Add(new(RunningField.PageNumber) { Format = format });
                index += 5;
            }
            else if (current == '{' && remaining.StartsWith("{NUMPAGES}", StringComparison.OrdinalIgnoreCase))
            {
                FlushText();
                parts.Add(new(RunningField.PageCount) { Format = format });
                index += 9;
            }
            else text.Append(current);
        }
        FlushText();
        return parts.ToImmutable();

        void FlushText()
        {
            if (text.Length == 0) return;
            parts.Add(new(RunningField.Text, text.ToString()) { Format = format });
            text.Clear();
        }
    }

    public string Resolve(int pageNumber, int pageCount) =>
        string.Concat(GetParts().Select(part => ResolvePart(part, pageNumber, pageCount)));

    internal static string ResolvePart(RunningTextPart part, int pageNumber, int pageCount) => part.Kind switch
    {
        RunningField.PageNumber => pageNumber.ToString(CultureInfo.InvariantCulture),
        RunningField.PageCount => pageCount.ToString(CultureInfo.InvariantCulture),
        _ => part.Literal ?? ""
    };

    public static string Escape(string text) => text.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);
}

public sealed record PageHeaderFooter(
    RunningPageText? Header = null, RunningPageText? Footer = null,
    RunningPageText? FirstHeader = null, RunningPageText? FirstFooter = null,
    RunningPageText? EvenHeader = null, RunningPageText? EvenFooter = null,
    bool DifferentFirstPage = false, bool DifferentEvenPages = false,
    double HeaderDistance = 24, double FooterDistance = 24)
{
    [JsonIgnore]
    public bool NeedsPageCount => Bands().Any(band => band.GetParts().Any(part => part.Kind == RunningField.PageCount));

    public RunningPageText? ForPage(bool header, int pageNumber) => ForPage(header, pageNumber, pageNumber == 1);

    public RunningPageText? ForPage(bool header, int pageNumber, bool firstInSection) => firstInSection && DifferentFirstPage
        ? header ? FirstHeader : FirstFooter
        : pageNumber % 2 == 0 && DifferentEvenPages
            ? header ? EvenHeader : EvenFooter
            : header ? Header : Footer;

    internal RunningPageText? GetBand(bool header, TextPageVariant variant) => variant switch
    {
        TextPageVariant.Regular => header ? Header : Footer,
        TextPageVariant.First => header ? FirstHeader : FirstFooter,
        TextPageVariant.Even => header ? EvenHeader : EvenFooter,
        _ => throw new ArgumentOutOfRangeException(nameof(variant))
    };

    internal PageHeaderFooter WithBand(bool header, TextPageVariant variant, RunningPageText? text) => (header, variant) switch
    {
        (true, TextPageVariant.Regular) => this with { Header = text },
        (false, TextPageVariant.Regular) => this with { Footer = text },
        (true, TextPageVariant.First) => this with { FirstHeader = text },
        (false, TextPageVariant.First) => this with { FirstFooter = text },
        (true, TextPageVariant.Even) => this with { EvenHeader = text },
        (false, TextPageVariant.Even) => this with { EvenFooter = text },
        _ => throw new ArgumentOutOfRangeException(nameof(variant))
    };

    internal IEnumerable<RunningPageText> Bands() => new[] { Header, Footer, FirstHeader, FirstFooter, EvenHeader, EvenFooter }
        .OfType<RunningPageText>();
}

public sealed record SetPageHeaderFooter(PageHeaderFooter? HeaderFooter) : TextSectionFormatEdit
{
    internal override Guid? SectionAnchor => null;
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持页眉和页脚。");
        DocumentValidation.HeaderFooter(HeaderFooter);
        return text.HeaderFooter == HeaderFooter ? text : text with { HeaderFooter = HeaderFooter };
    }
}
