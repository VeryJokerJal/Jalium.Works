using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static ImmutableArray<byte> ReadWorkbookVba(PackageReader package, string owner, DocumentFormat format,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var relationships = package.RelationshipTypes(owner);
        if (relationships.Any(type => type is "xlMacrosheet" or "xlIntlMacrosheet"))
            notices.Add(Loss("XLS-EXCEL4-MACRO", owner, "Excel 4.0 宏工作表仅随原件保留。"));

        var projects = package.RelatedParts(owner, VbaProjectRelationship).Take(2).ToArray();
        if (projects.Any(part => package.RelationshipTypes(part).Any(VbaSignatureName)) ||
            package.Parts.Any(part => VbaSignatureName(Path.GetFileNameWithoutExtension(part))))
            notices.Add(Loss("XLS-VBA-SIGNATURE", "VBA 项目签名", "源文件含尚未验证的 VBA 签名。重写工作簿时会移除签名部件。"));
        if (projects.Length == 0 && !relationships.Contains("vbaProject") &&
            !package.Parts.Any(part => part.EndsWith("/vbaProject.bin", StringComparison.OrdinalIgnoreCase)))
            return [];

        if (format.AllowsWorkbookVba() && projects is [var project] &&
            string.Equals(package.ContentTypeOf(project), VbaProjectContentType, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                byte[] bytes = package.ReadEmbeddedPart(project, OfficeVbaPayload.MaximumBytes);
                if (!OfficeVbaPayload.IsProjectPart(bytes) || !new CompoundFileReader(bytes, package.Cancellation).Contains("VBA"))
                    throw new InvalidDataException("VBA 项目存储无效。");
                if (package.RelationshipTypes(project).Any(type => !VbaSignatureName(type)))
                    notices.Add(Loss("XLS-VBA-RELATIONS", project, "VBA 项目的其他扩展关系仅随原件保留。"));
                return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
            }
            catch (Exception error) when (error is InvalidDataException or IOException)
            {
                notices.Add(Loss("OOXML-MACRO", project, "VBA 项目无法读取，仅随原始文件保留。"));
                return [];
            }
        }
        notices.Add(Loss("OOXML-MACRO", owner, "VBA 项目或工作簿关系不符合含宏格式。完整内容仅随原件保留。"));
        return [];
    }

    private static bool VbaSignatureName(string name) => name is not null &&
        name.StartsWith("vbaProjectSignature", StringComparison.OrdinalIgnoreCase);

    private static void WriteWorkbookVba(PackageWriter package, WorkbookVbaProject project,
        List<(string Id, string Type, string Target)> relationships)
    {
        package.AddEmbeddedPart("xl/vbaProject.bin", project.Bytes.AsSpan(), VbaProjectContentType);
        relationships.Add(("rIdVbaProject", VbaProjectRelationship, "vbaProject.bin"));
    }
}
