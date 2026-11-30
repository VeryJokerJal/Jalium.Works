using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string VbaProjectRelationship = "http://schemas.microsoft.com/office/2006/relationships/vbaProject";
    private const string VbaProjectContentType = "application/vnd.ms-office.vbaProject";

    private static PresentationVbaProject? ReadPresentationVba(PackageReader package, string owner, DocumentFormat format,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var related = package.RelatedParts(owner, VbaProjectRelationship).Take(2).ToArray();
        if (related.Length == 0) return null;
        if (format.AllowsVba() && related is [var project] &&
            string.Equals(package.ContentTypeOf(project), VbaProjectContentType, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                byte[] bytes = package.ReadEmbeddedPart(project, PresentationVbaProject.MaximumBytes);
                if (PresentationVbaProject.IsProjectPart(bytes))
                    return new(ImmutableCollectionsMarshal.AsImmutableArray(bytes));
            }
            catch (InvalidDataException error)
            {
                notices.Add(Loss("OOXML-MACRO", project, error.Message));
                return null;
            }
        }
        notices.Add(Loss("OOXML-MACRO", owner, "VBA 项目部件或关系无效，完整内容随原文件保留。"));
        return null;
    }

    private static void WritePresentationVba(PackageWriter package, PresentationDocument document, DocumentFormat format,
        List<(string Id, string Type, string Target)> relations)
    {
        if (!format.AllowsVba() || document.VbaProject is not { } project) return;
        package.AddEmbeddedPart("ppt/vbaProject.bin", project.Bytes.AsSpan(), VbaProjectContentType);
        relations.Add(("rIdVbaProject", VbaProjectRelationship, "vbaProject.bin"));
    }
}
