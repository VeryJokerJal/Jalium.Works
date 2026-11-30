using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string WordVbaDataRelationship = "http://schemas.microsoft.com/office/2006/relationships/wordVbaData";
    private const string WordVbaDataContentType = "application/vnd.ms-word.vbaData+xml";

    private static WordVbaProject? ReadWordVba(PackageReader package, string owner, DocumentFormat format,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        try
        {
            var projects = package.RelatedParts(owner, VbaProjectRelationship).Take(2).ToArray();
            if (projects.Any(part => package.RelationshipTypes(part).Any(VbaSignatureName)) ||
                package.Parts.Any(part => VbaSignatureName(Path.GetFileNameWithoutExtension(part))))
                notices.Add(Loss("DOC-VBA-SIGNATURE", "VBA 项目签名", "源文件含尚未验证的 VBA 签名。重新生成的文件会省略签名部件。"));
            int links = package.RelationshipTypes(owner).Count(type => type == "vbaProject");
            if (links == 0 && !package.Parts.Any(part => part.EndsWith("/vbaProject.bin", StringComparison.OrdinalIgnoreCase))) return null;

            if (!format.AllowsWordVba() || links != 1 || projects is not [var project] ||
                !string.Equals(package.ContentTypeOf(project), VbaProjectContentType, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("VBA 项目关系或类型不符合 Word 含宏格式。");

            var data = package.RelatedParts(project, WordVbaDataRelationship).Take(2).ToArray();
            var projectLinks = package.RelationshipTypes(project);
            if (projectLinks.Count(type => type == "wordVbaData") != 1 || data is not [var supplemental] ||
                !string.Equals(package.ContentTypeOf(supplemental), WordVbaDataContentType, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("VBA 补充数据关系或类型无效。");

            if (projectLinks.Any(type => type != "wordVbaData" && !VbaSignatureName(type)) || package.RelationshipTypes(supplemental).Count != 0)
                notices.Add(Loss("DOC-VBA-RELATIONS", project, "VBA 项目的其他扩展关系仅随原文件保留。"));

            byte[] payload = package.ReadEmbeddedPart(project, OfficeVbaPayload.MaximumBytes);
            byte[] metadata = package.ReadEmbeddedPart(supplemental, OfficeVbaPayload.MaximumBytes);
            package.CheckCancellation();
            return new(ImmutableCollectionsMarshal.AsImmutableArray(payload), ImmutableCollectionsMarshal.AsImmutableArray(metadata), package.Cancellation);
        }
        catch (Exception error) when (error is InvalidDataException or IOException)
        {
            notices.Add(Loss("OOXML-MACRO", owner, $"Word 的 VBA 项目仅随原文件保留。{error.Message}"));
            return null;
        }
    }

    private static void WriteWordVba(PackageWriter package, WordVbaProject project,
        List<(string Id, string Type, string Target)> relationships)
    {
        const string owner = "word/vbaProject.bin";
        package.AddEmbeddedPart(owner, project.Bytes.AsSpan(), VbaProjectContentType);
        package.AddEmbeddedPart("word/vbaData.xml", project.SupplementalData.AsSpan(), WordVbaDataContentType);
        package.Relationships(owner, ("rId1", WordVbaDataRelationship, "vbaData.xml"));
        relationships.Add(("rIdVbaProject", VbaProjectRelationship, "vbaProject.bin"));
    }
}
