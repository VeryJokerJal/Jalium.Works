using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static ImmutableArray<WorksheetMerge> ReadMerges(PackageReader package, XElement? parent, int sheet, string location,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (parent is null) return [];
        var merged = ImmutableArray.CreateBuilder<WorksheetMerge>();
        bool loss = parent.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != "count");
        foreach (var element in parent.Elements())
        {
            package.CheckCancellation();
            if (merged.Count >= WorksheetMerges.MaximumMerges)
            {
                loss = true;
                break;
            }
            if (element.Name != parent.Name.Namespace + "mergeCell" || element.HasElements ||
                element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != "ref") ||
                Attr(element, "ref") is not { } address || !ParseCellRange(address, out var range) ||
                !WorksheetMerges.ValidRange(range) || merged.Any(item => item.Range.Intersects(range)))
            {
                loss = true;
                continue;
            }
            merged.Add(new WorksheetMerge(package.Identity(MergeKey(sheet, merged.Count)), range));
        }
        if (loss) notices.Add(Loss("XLS-MERGE", location, "部分合并区域超出容量、格式无效或存在重叠。请保留原文件。"));
        return merged.ToImmutable();
    }

    private static XElement? WriteMerges(PackageWriter package, ImmutableArray<WorksheetMerge> merges, int sheet)
    {
        if (merges.IsEmpty) return null;
        return new XElement(S + "mergeCells", new XAttribute("count", merges.Length), merges.Select((merge, index) =>
        {
            package.Identity(MergeKey(sheet, index), merge.Id);
            return new XElement(S + "mergeCell", new XAttribute("ref", merge.Range.ToString()));
        }));
    }

    private static string MergeKey(int sheet, int index) => $"sheet:{sheet}:merge:{index}";
}
