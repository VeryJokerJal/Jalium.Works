using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    /// <summary>Read-only package access for sibling document formats. Reuses the same bounded ZIP/XML reader.</summary>
    internal sealed class PackageView(byte[] content, CancellationToken token) : IDisposable
    {
        private readonly PackageReader reader = new(content, token);
        internal IEnumerable<string> Parts => reader.Parts;
        internal bool HasExternalRelationships => reader.HasUnmodeledExternalRelationships;
        internal bool HasSignatures => reader.HasPackageSignatures;
        internal string? ContentTypeOf(string part) => reader.ContentTypeOf(part);
        internal XElement Xml(string part) => reader.Xml(part);
        internal string? Related(string owner, string type, string? id = null) => reader.Related(owner, type, id);
        internal IEnumerable<string> RelatedParts(string owner, string type) => reader.RelatedParts(owner, type);
        public void Dispose() => reader.Dispose();
    }
}
