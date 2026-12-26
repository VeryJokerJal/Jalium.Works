using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private sealed partial class Reader
    {
        private void GuideLoss() => Loss("ODT-RUBY", "拼音指南", "不支持的注音位置、字号或范围已简化，保留对应的正文。");

        private TextPhoneticGuide? ReadGuide(XElement ruby, int start, int length)
        {
            if (ruby.Element(Text + "ruby-text") is not { HasElements: false } reading ||
                reading.ElementsAfterSelf(Text + "ruby-text").Any() || reading.Value.Length > TextPhoneticGuides.MaximumReadingLength)
                return null;
            var style = _styles.Get("ruby", Attr(ruby, Text + "style-name"));
            var font = _styles.Get("text", Attr(reading, Text + "style-name"), defaults: false);
            if (style[Style + "ruby-position"] is not (null or "above")) GuideLoss();
            var alignment = style[Style + "ruby-align"] switch
            {
                "left" => TextPhoneticAlignment.Left,
                "right" => TextPhoneticAlignment.Right,
                "distribute-letter" => TextPhoneticAlignment.DistributeLetter,
                "distribute-space" => TextPhoneticAlignment.DistributeSpace,
                _ => TextPhoneticAlignment.Center
            };

            var language = font[Style + "rfc-language-tag"] ?? font[Style + "rfc-language-tag-asian"];
            if (language is null && (font[Fo + "language"] ?? font[Style + "language-asian"]) is { } primary && primary != "none")
            {
                var country = font[Fo + "country"] ?? font[Style + "country-asian"];
                language = country is null or "none" ? primary : primary + "-" + country;
            }
            if (language is not null && !TextProofing.ValidLanguage(language))
            {
                language = null;
                GuideLoss();
            }
            var size = font[Fo + "font-size"] ?? font[Style + "font-size-asian"];
            double points = size is null ? 6 : Length(size);
            if (points is not (>= 1 and <= 200)) { points = 6; GuideLoss(); }
            double rounded = Math.Round(points * 2) / 2;
            if (Math.Abs(points - rounded) > .001) GuideLoss();
            return new(start, length, reading.Value, language ?? "und", rounded, alignment);
        }
    }

    private sealed partial class Writer
    {
        private XElement WriteGuide(TextPhoneticGuide guide, XElement basis)
        {
            var alignment = guide.Alignment switch
            {
                TextPhoneticAlignment.Left => "left",
                TextPhoneticAlignment.Right => "right",
                TextPhoneticAlignment.DistributeLetter => "distribute-letter",
                TextPhoneticAlignment.DistributeSpace => "distribute-space",
                _ => "center"
            };
            var ruby = _bodyStyles.Register("ruby", null, new XElement(Style + "ruby-properties",
                Attribute(Style + "ruby-align", alignment), Attribute(Style + "ruby-position", "above")));
            var language = guide.Language.Split('-');
            var font = _bodyStyles.Register("text", null, new XElement(Style + "text-properties",
                Attribute(Style + "rfc-language-tag", guide.Language),
                Attribute(Fo + "language", language[0].Length is 2 or 3 ? language[0] : null),
                Attribute(Fo + "country", language is [_, { Length: 2 } country] && country.All(char.IsAsciiLetter) ? country : null),
                Attribute(Fo + "font-size", Point(guide.PointSize)),
                Attribute(Style + "font-size-asian", Point(guide.PointSize))));
            return new XElement(Text + "ruby", Attribute(Text + "style-name", ruby), basis,
                new XElement(Text + "ruby-text", Attribute(Text + "style-name", font), guide.Reading));
        }
    }
}
