using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum RunningField { Text, PageNumber, PageCount }
public readonly record struct RunningTextPart(RunningField Kind, string? Literal = null);

public sealed record RunningPageText(string Template, ParagraphAlignment Alignment = ParagraphAlignment.Left)
{
    public const int MaximumLength = 4_096;

    public ImmutableArray<RunningTextPart> GetParts()
    {
        var parts = ImmutableArray.CreateBuilder<RunningTextPart>();
        var text = new StringBuilder();
        for (int index = 0; index < Template.Length; index++)
        {
            char current = Template[index];
            if (current is '{' or '}' && index + 1 < Template.Length && Template[index + 1] == current)
            {
                text.Append(current);
                index++;
                continue;
            }
            var remaining = Template.AsSpan(index);
            if (current == '{' && remaining.StartsWith("{PAGE}", StringComparison.OrdinalIgnoreCase))
            {
                FlushText();
                parts.Add(new(RunningField.PageNumber));
                index += 5;
            }
            else if (current == '{' && remaining.StartsWith("{NUMPAGES}", StringComparison.OrdinalIgnoreCase))
            {
                FlushText();
                parts.Add(new(RunningField.PageCount));
                index += 9;
            }
            else text.Append(current);
        }
        FlushText();
        return parts.ToImmutable();

        void FlushText()
        {
            if (text.Length == 0) return;
            parts.Add(new(RunningField.Text, text.ToString()));
            text.Clear();
        }
    }

    public string Resolve(int pageNumber, int pageCount) => string.Concat(GetParts().Select(part => part.Kind switch
    {
        RunningField.PageNumber => pageNumber.ToString(CultureInfo.InvariantCulture),
        RunningField.PageCount => pageCount.ToString(CultureInfo.InvariantCulture),
        _ => part.Literal
    }));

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
