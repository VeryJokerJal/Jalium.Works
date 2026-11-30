using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>The opaque VBA project and the supplemental data part from a macro-enabled Word package.</summary>
public sealed record WordVbaProject
{
    internal const string SupplementalNamespace = "http://schemas.microsoft.com/office/word/2006/wordml";

    [JsonConverter(typeof(OfficeVbaBytesConverter))]
    public ImmutableArray<byte> Bytes { get; }

    [JsonConverter(typeof(OfficeVbaBytesConverter))]
    public ImmutableArray<byte> SupplementalData { get; }

    [JsonConstructor]
    public WordVbaProject(ImmutableArray<byte> bytes, ImmutableArray<byte> supplementalData)
        : this(bytes, supplementalData, CancellationToken.None) { }

    internal WordVbaProject(ImmutableArray<byte> bytes, ImmutableArray<byte> supplementalData, CancellationToken token)
    {
        if (!OfficeVbaPayload.IsProjectPart(bytes.AsSpan()) ||
            !new CompoundFileReader(ImmutableCollectionsMarshal.AsArray(bytes)!, token).Contains("VBA"))
            throw new InvalidDataException("Word 的 VBA 项目存储无效。");
        if (supplementalData.IsDefaultOrEmpty || supplementalData.Length > OfficeVbaPayload.MaximumBytes)
            throw new InvalidDataException("Word 的 VBA 补充数据缺失或超出 Office 部件预算。");
        try
        {
            using var input = new MemoryStream(ImmutableCollectionsMarshal.AsArray(supplementalData)!, writable: false);
            using var xml = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = OfficeVbaPayload.MaximumBytes
            });
            xml.MoveToContent();
            if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "vbaSuppData" || xml.NamespaceURI != SupplementalNamespace)
                throw new InvalidDataException("Word 的 VBA 补充数据根元素无效。");
            int nodes = 0;
            while (xml.Read())
                if ((++nodes & 2047) == 0) token.ThrowIfCancellationRequested();
        }
        catch (XmlException error)
        {
            throw new InvalidDataException("Word 的 VBA 补充数据不是有效的 XML。", error);
        }
        Bytes = bytes;
        SupplementalData = supplementalData;
    }
}
