using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed record NativeWordCitation(XElement Begin, XElement[] Instruction, XElement Separator,
        XElement[] Cache, XElement End, string Code);

    private static bool TryWordCitationControl(XElement control, out NativeWordCitation? citation)
    {
        citation = null;
        var ns = control.Name.Namespace;
        if (control.Name != ns + "sdt" || control.Elements().Any(child => child.Name != ns + "sdtPr" && child.Name != ns + "sdtContent") ||
            control.Element(ns + "sdtPr") is not { } properties || properties.Element(ns + "citation") is null ||
            properties.Elements().Any(child => child.Name != ns + "id" && child.Name != ns + "citation") ||
            control.Element(ns + "sdtContent") is not { } content) return false;
        citation = ReadWordCitation(content.Elements().ToArray(), ns);
        return citation is not null;
    }

    private static NativeWordCitation? ReadWordCitation(XElement[] runs, XNamespace ns)
    {
        if (runs.Length < 4 || Marker(runs[0]) != "begin" || Marker(runs[^1]) != "end" ||
            runs.Any(run => run.Name != ns + "r")) return null;
        int split = Array.FindIndex(runs, 1, run => Marker(run) == "separate");
        if (split < 2) return null;
        var instruction = runs[1..split];
        if (instruction.Any(run => run.Elements().Count() != 1 || run.Element(ns + "instrText") is null)) return null;
        string code = string.Concat(instruction.Select(run => run.Element(ns + "instrText")!.Value));
        if (!TextBibliography.IsCitation(code)) return null;
        var cache = runs[(split + 1)..^1];
        if (cache.Any(run => run.Elements().Any(child => child.Name.Namespace != ns || child.Name.LocalName is not ("rPr" or "t" or "tab" or "br" or "cr" or "lastRenderedPageBreak"))))
            return null;
        return new(runs[0], instruction, runs[split], cache, runs[^1], code);

        string? Marker(XElement run) => run.Elements().Count(node => node.Name != ns + "rPr") == 1 &&
            run.Element(ns + "fldChar") is { HasElements: false } marker ? Attr(marker, "fldCharType") : null;
    }

    private static void WrapWordCitations(XElement paragraph, Func<int> nextId)
    {
        var ns = paragraph.Name.Namespace;
        var children = paragraph.Elements().ToArray();
        int opening = -1, depth = 0;
        for (int index = 0; index < children.Length; index++)
        {
            var run = children[index];
            string? marker = run.Name == ns + "r" ? Attr(run.Element(ns + "fldChar"), "fldCharType") : null;
            switch (marker)
            {
                case "begin":
                    if (depth++ == 0) opening = index;
                    break;
                case "end" when depth > 0:
                    if (--depth != 0 || opening < 0) break;
                    var pocket = children[opening..(index + 1)];
                    if (ReadWordCitation(pocket, ns) is null) break;
                    var content = new XElement(ns + "sdtContent");
                    pocket[0].AddBeforeSelf(new XElement(ns + "sdt",
                        new XElement(ns + "sdtPr", new XElement(ns + "id", new XAttribute(ns + "val", nextId())), new XElement(ns + "citation")),
                        content));
                    foreach (var node in pocket)
                    {
                        node.Remove();
                        content.Add(node);
                    }
                    break;
            }
        }
    }
}
