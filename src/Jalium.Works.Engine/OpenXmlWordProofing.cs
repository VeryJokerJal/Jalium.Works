using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static TextProofingSettings? ReadWordDefaultProofing(PackageReader package, string part)
    {
        if (package.Related(part, "styles") is not { } path) return null;
        var defaults = Child(Child(Child(package.TryXml(path), "docDefaults"), "rPrDefault"), "rPr");
        string? language = ReadProofingLanguage(defaults);
        bool disabled = PageFlag(Child(defaults, "noProof"));
        return language is not null || disabled ? new(language, !disabled) : null;
    }

    private static TextParagraphProofing? ReadWordParagraphProofing(XElement paragraph, XElement? properties, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var marker = Child(properties, "rPr");
        string? language = ReadProofingLanguage(marker);
        bool disabled = PageFlag(Child(marker, "noProof"));
        var runs = paragraph.Descendants(paragraph.Name.Namespace + "r")
            .Where(run => Child(run, "t") is not null && !run.Ancestors().Any(parent => parent.Name.LocalName is "del" or "moveFrom" or "txbxContent"))
            .Select(run => Child(run, "rPr"))
            .Select(run => (Language: ReadProofingLanguage(run) ?? language,
                Disabled: Child(run, "noProof") is { } noProof ? PageFlag(noProof) : disabled))
            .Distinct().Take(2).ToArray();
        if (runs.Length == 1) (language, disabled) = runs[0];
        else if (runs.Length > 1)
            notices.Add(Loss("DOC-PROOFING-RUNS", part, "同一段落内的多种校对语言或局部忽略设置随源文件保留。"));
        return language is not null || disabled ? new(language, disabled) : null;
    }

    private static string? ReadProofingLanguage(XElement? properties)
    {
        var language = Child(properties, "lang");
        string? tag = Attr(language, "val") ?? Attr(language, "eastAsia") ?? Attr(language, "bidi");
        return TextProofing.ValidLanguage(tag) ? tag : null;
    }

    private static IEnumerable<XElement> WriteProofingProperties(string? language, bool disabled)
    {
        if (disabled) yield return new XElement(W + "noProof");
        if (language is null) yield break;
        var primary = language.Split('-', 2)[0].ToLowerInvariant();
        yield return new XElement(W + "lang", new XAttribute(W + "val", language), primary switch
        {
            "zh" or "ja" or "ko" => new XAttribute(W + "eastAsia", language),
            "ar" or "he" or "fa" or "ur" => new XAttribute(W + "bidi", language),
            _ => null
        });
    }

    private static XElement WriteProofedRun(TextRun model, TextParagraphProofing? proofing)
    {
        var run = WriteRun(model);
        if (proofing is not { } options || options.Language is null && !options.Disabled) return run;
        var properties = Child(run, "rPr");
        if (properties is null)
        {
            properties = new XElement(W + "rPr");
            run.AddFirst(properties);
        }
        properties.Add(WriteProofingProperties(options.Language, options.Disabled));
        return run;
    }
}
