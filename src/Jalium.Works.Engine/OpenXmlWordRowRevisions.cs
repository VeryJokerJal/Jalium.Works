using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed record WordRowSourceRevision(XElement Mark, XElement Projection);

    private static Dictionary<int, WordRowSourceRevision> ReadWordRowRevisions(XElement[] rows, WordRevisionReader revisions,
        TextNavigationReader navigation)
    {
        var marks = new Dictionary<int, WordRowSourceRevision>();
        for (int index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            var candidates = Child(row, "trPr")?.Elements().Where(element => element.Name.LocalName is "ins" or "del").ToArray() ?? [];
            if (candidates.Length == 0) continue;
            if (candidates.Length != 1 || NormalizeWordRowRevision(row, candidates[0], navigation) is not { } projection)
            {
                revisions.Loss();
                return [];
            }
            marks.Add(index, new(candidates[0], projection));
        }
        if (marks.Count > 0 && (marks.Count == rows.Length && marks.Values.All(item => item.Mark.Name.LocalName == "del") ||
            rows.Any(row => Items(row, "tc").Any(cell => Child(Child(cell, "tcPr"), "vMerge") is not null))))
        {
            revisions.Loss();
            return [];
        }
        return marks;
    }

    private static XElement? NormalizeWordRowRevision(XElement row, XElement mark, TextNavigationReader navigation)
    {
        if (row.Elements().Any(item => item.Name.LocalName is not ("trPr" or "tblPrEx" or "tc") &&
            !navigation.IsColumnBookmarkMarker(item))) return null;
        bool deleted = mark.Name.LocalName == "del";
        bool companions = false;
        foreach (var cell in Items(row, "tc"))
        {
            if (cell.Elements().Any(item => item.Name.LocalName is not ("tcPr" or "p") && !navigation.IsColumnBookmarkMarker(item)) ||
                cell.Descendants().Any(item => item.Name.LocalName is ("bookmarkStart" or "bookmarkEnd" or "hyperlink" or "fldSimple" or
                    "fldChar" or "instrText" or "commentRangeStart" or "commentRangeEnd" or "commentReference" or "permStart" or "permEnd" or
                    "footnoteReference" or "endnoteReference" or "drawing" or "object" or "pict" or "sdt" or "oMath" or "oMathPara" or
                    "moveFrom" or "moveTo" or "moveFromRangeStart" or "moveToRangeStart" or "hMerge" or "cellMerge" or "cellIns" or "cellDel") &&
                    !navigation.IsColumnBookmarkMarker(item)))
                return null;
            foreach (var paragraph in Items(cell, "p"))
            {
                var marker = Child(Child(paragraph, "pPr"), "rPr");
                var boundaries = marker?.Elements().Where(item => item.Name.LocalName is "ins" or "del").ToArray() ?? [];
                if (boundaries.Length > 1 || boundaries.Length == 1 && !Companion(boundaries[0])) return null;
                companions |= boundaries.Length != 0;
                if (!deleted) continue;
                var wrapped = Items(paragraph, "del").ToArray();
                if (paragraph.Descendants().Any(item => item.Name.LocalName is "ins" or "pPrChange" or "rPrChange") ||
                    paragraph.Descendants().Count(item => item.Name.LocalName == "del") != wrapped.Length + boundaries.Length ||
                    wrapped.Length > 0 && (boundaries.Length == 0 || paragraph.Elements().Any(item => item.Name.LocalName is not
                        ("pPr" or "proofErr" or "del") && !navigation.IsColumnBookmarkMarker(item)) || wrapped.Any(item => !Companion(item) || item.Elements().Any(run =>
                            run.Name.LocalName != "r" || UnsupportedWordRunFormat(Child(run, "rPr")) ||
                            run.Elements().Any(leaf => leaf.Name.LocalName is not
                                ("rPr" or "t" or "delText" or "tab" or "br" or "cr" or "noBreakHyphen" or "lastRenderedPageBreak"))))))
                    return null;
            }
        }
        if (!companions) return row;

        // Word can mark both the row and the paragraph endings or text that it removed with the row.
        // Rebuild that row's restorable content before reading its paragraphs.
        var projection = new XElement(row);
        foreach (var paragraph in Items(projection, "tc").SelectMany(cell => Items(cell, "p")))
        {
            Child(Child(Child(paragraph, "pPr"), "rPr"), mark.Name.LocalName)?.Remove();
            if (!deleted) continue;
            foreach (var wrapper in Items(paragraph, "del").ToArray())
            {
                foreach (var text in ChildrenDeep(wrapper, "delText")) text.Name = text.Name.Namespace + "t";
                wrapper.ReplaceWith(wrapper.Elements().ToArray());
            }
        }
        return projection;

        bool Companion(XElement item) => item.Name == mark.Name &&
            Attr(item, "author") == Attr(mark, "author") && Attr(item, "date") == Attr(mark, "date") &&
            Attr(item, "dateUtc") == Attr(mark, "dateUtc");
    }
}
