using System.Collections.Immutable;
using System.Net;
using System.Text;

namespace Jalium.Works.Engine;

internal sealed partial class TextHtmlProjection
{
    private void ReadGuides(HtmlNode ruby, TextHtmlStyle style, ParagraphWriter target, string? href)
    {
        var start = target.GuideStart;
        bool hasReading = false;
        foreach (var child in ruby.Children)
        {
            document?.Token.ThrowIfCancellationRequested();
            if (child.Name == "rp") continue;
            if (child.Name == "rtc") { _guideLoss = true; continue; }
            if (child.Name != "rt")
            {
                Visit(child, style, target, href);
                continue;
            }

            hasReading = true;
            var font = ApplyStyle(style with { Text = style.Text with { PointSize = 6 } }, child);
            var buffer = new StringBuilder();
            if (font.Hidden) _hidden = true;
            else if (!TryRead(child, font, buffer)) _guideLoss = true;
            else
            {
                var alignment = ruby.Attribute("data-works-ruby-align") == "right" ?
                    TextPhoneticAlignment.Right : style.GuideAlignment;
                var language = font.Language ?? "und";
                if (!TextProofing.ValidLanguage(language)) { language = "und"; _guideLoss = true; }
                double points = font.Text.PointSize ?? 6;
                double rounded = Math.Clamp(Math.Round(points * 2) / 2, 1, 200);
                if (Math.Abs(rounded - points) > .001) _guideLoss = true;
                var reading = buffer.ToString();
                if (!font.Preformatted)
                    reading = string.Join(' ', reading.Split([' ', '\t', '\r', '\n', '\f'], StringSplitOptions.RemoveEmptyEntries));
                target.Guide(start, reading, language, rounded, alignment);
            }
            start = target.GuideStart;
        }
        if (!hasReading) _guideLoss = true;

        bool TryRead(HtmlNode parent, TextHtmlStyle inherited, StringBuilder result)
        {
            foreach (var item in parent.Children)
            {
                if (item.Text is { } raw)
                {
                    if (raw.Length > TextPhoneticGuides.MaximumReadingLength * 16) return false;
                    result.Append(WebUtility.HtmlDecode(raw));
                    if (result.Length > TextPhoneticGuides.MaximumReadingLength) return false;
                }
                else if (item.Name is "ruby" or "rt" or "rp" or "br" or "img" || TextHtmlMarkup.IsBlock(item.Name))
                    return false;
                else
                {
                    var nested = ApplyStyle(inherited, item);
                    if (nested.Hidden) { _hidden = true; continue; }
                    if (!TryRead(item, nested, result)) return false;
                }
            }
            return true;
        }
    }
}

internal static partial class TextHtmlFormat
{
    private sealed partial class HtmlWriter
    {
        // A reading can reveal a hidden part of the source even when its other runs are visible.
        private ImmutableArray<TextPhoneticGuide> VisibleGuides(TextParagraph paragraph, TextStyleProperties style)
        {
            var guides = paragraph.PhoneticGuides;
            if (guides.IsEmpty) return guides;
            ImmutableArray<TextPhoneticGuide>.Builder? result = null;
            int offset = 0, first = 0, copied = 0;
            foreach (var run in paragraph.Runs)
            {
                int end = offset + run.Text.Length;
                while (first < guides.Length && guides[first].Start + guides[first].Length <= offset) first++;
                if (first == guides.Length) break;
                if (end > offset && guides[first].Start < end && _styles.EffectiveRun(run.Format, style).Hidden == true)
                {
                    result ??= ImmutableArray.CreateBuilder<TextPhoneticGuide>();
                    while (copied < first) result.Add(guides[copied++]);
                    while (copied < guides.Length && guides[copied].Start < end) copied++;
                }
                offset = end;
            }
            if (result is null) return guides;
            while (copied < guides.Length) result.Add(guides[copied++]);
            return result.ToImmutable();
        }

        private void BeginGuide(TextPhoneticGuide guide)
        {
            var alignment = guide.Alignment switch
            {
                TextPhoneticAlignment.Left => "start",
                TextPhoneticAlignment.DistributeLetter => "space-between",
                TextPhoneticAlignment.DistributeSpace => "space-around",
                _ => "center"
            };
            output.Write("<ruby");
            Attribute("style", "ruby-align:" + alignment + ";");
            if (guide.Alignment == TextPhoneticAlignment.Right) Attribute("data-works-ruby-align", "right");
            output.Write(">");
        }

        private void EndGuide(TextPhoneticGuide guide)
        {
            output.Write("<rt");
            Attribute("lang", guide.Language);
            var alignment = guide.Alignment == TextPhoneticAlignment.Right ? "text-align:right;" : "";
            Attribute("style", "font-size:" + Number(guide.PointSize) + "pt;" + alignment);
            output.Write(">");
            Escape(guide.Reading);
            output.Write("</rt></ruby>");
        }
    }
}
