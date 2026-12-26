using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace DrawingCreationNamespace = "http://schemas.microsoft.com/office/drawing/2014/main";

    internal static PresentationCopyRelationship CopyRelationshipKind(string type) =>
        type == ModernReviewRelationship + "comments" ? PresentationCopyRelationship.ModernComment :
        type == "http://schemas.microsoft.com/office/2007/relationships/media" ? PresentationCopyRelationship.Media :
        WorksheetOfficeRelationshipName(type) switch
        {
            "slideLayout" or "slideMaster" or "notesMaster" or "handoutMaster" or "theme" or "themeOverride" => PresentationCopyRelationship.Shared,
            "image" or "audio" or "video" or "media" => PresentationCopyRelationship.Media,
            "slide" or "hyperlink" => PresentationCopyRelationship.Slide,
            "comments" => PresentationCopyRelationship.Comment,
            _ => PresentationCopyRelationship.Owned
        };

    private sealed partial class PresentationInsertionWriter
    {
        private HashSet<uint>? _creationIds;

        private void WriteNativeCopy(Guid id, PresentationNativeSlideCopy copy, PresentationSlideOrderEdit order,
            IReadOnlyDictionary<Guid, uint> showNumbers, string? comments)
        {
            string slidePart = Pages[id].Part;
            var paths = copy.Parts.ToDictionary(path => path, path => path == copy.Source ? slidePart : Reserve(path), StringComparer.OrdinalIgnoreCase);
            var slide = _package.Xml(copy.Source);
            // Reattach only the surviving threads after the copy's native IDs are known.
            if (ModernCommentExtensions(slide).Any()) RemoveModernCommentExtension(slide);
            XElement? notes = copy.Notes is { } notesPart ? _package.Xml(notesPart) : null;
            RebaseNativeSlideIds(id, slide, notes);
            RemapCopiedSlideNumbers(slide, order);
            if (notes is not null) RemapCopiedSlideNumbers(notes, order);

            if (copy.Hidden is { } hidden) slide.SetAttributeValue("show", hidden ? "0" : "1");
            if (copy.NotesEdit is { } revised)
                PatchPresentationNoteText(notes ?? throw InvalidPresentationPatch(), revised, _package.Cancellation);
            var charts = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
            var workbooks = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            if (!copy.Shapes.IsEmpty)
            {
                var native = UniquePresentationShapes(Child(Child(slide, "cSld"), "spTree"));
                foreach (var shape in copy.Shapes)
                {
                    _package.CheckCancellation();
                    if (!native.TryGetValue(shape.NativeId, out var element)) throw InvalidPresentationPatch();
                    PatchPresentationShape(element, shape, native, showNumbers, _package.Cancellation);
                    if (shape.Chart is { } chart)
                    {
                        if (RelationshipId(SlideChartElement(element)) is not { } relationship ||
                            !string.Equals(_package.Related(copy.Source, "chart", relationship), chart.Source.Part, StringComparison.OrdinalIgnoreCase) ||
                            !paths.ContainsKey(chart.Source.Part) ||
                            chart.Source.Embedded is { } workbook && !paths.ContainsKey(workbook.Part))
                            throw InvalidPresentationPatch();
                        PatchOfficeChart(_package, chart, charts, workbooks);
                    }
                }
            }

            foreach (var from in copy.Parts)
            {
                _package.CheckCancellation();
                string target = paths[from];
                string contentType = _package.ContentTypeOf(from) ?? throw InvalidPresentationPatch();
                _types.Add(new XElement(Types + "Override", new XAttribute("PartName", PresentationPartTarget(target)),
                    new XAttribute("ContentType", contentType)));
                if (from == copy.Source)
                    _parts.Add(target, slide);
                else if (from == copy.Notes && notes is not null)
                    _parts.Add(target, notes);
                else if (charts.TryGetValue(from, out var chart))
                    _parts.Add(target, chart);
                else if (workbooks.TryGetValue(from, out var workbook))
                    _binaries.Add(target, workbook);
                else
                    _binaries.Add(target, _package.ReadEmbeddedPart(from, (int)PackageReader.MaximumPatchedPartBytes, allowEmpty: true));
                CopyNativeRelationships(from, target, paths, copy, from == copy.Source ? comments : null);
            }
            foreach (var (key, identity) in copy.Identities)
                _identities.Add(new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", identity)));
        }

        private void CopyNativeRelationships(string from, string target, Dictionary<string, string> paths,
            PresentationNativeSlideCopy copy, string? comments)
        {
            string original = WorksheetRelationshipsPath(from);
            bool copiedComments = false;
            if (_package.ContainsPart(original))
            {
                var raw = _package.Xml(original);
                var edges = _package.DrawingRelationships(from).ToDictionary(edge => edge.Id, StringComparer.Ordinal);
                foreach (var entry in raw.Elements(Relations + "Relationship").ToArray())
                {
                    if (Attr(entry, "Id") is not { } id || !edges.TryGetValue(id, out var edge)) throw InvalidPresentationPatch();
                    if (edge.External) continue;
                    var kind = CopyRelationshipKind(edge.Type);
                    if (from == copy.Source && kind == PresentationCopyRelationship.ModernComment)
                    {
                        entry.Remove();
                        continue;
                    }
                    if (from == copy.Source && kind == PresentationCopyRelationship.Comment)
                    {
                        if (comments is null) entry.Remove();
                        else
                        {
                            entry.SetAttributeValue("Target", PresentationPartTarget(comments));
                            copiedComments = true;
                        }
                        continue;
                    }
                    bool notesBacklink = from == copy.Notes && string.Equals(edge.Target, copy.Source, StringComparison.OrdinalIgnoreCase);
                    string destination = kind == PresentationCopyRelationship.Slide && !notesBacklink
                        ? edge.Target : paths.GetValueOrDefault(edge.Target, edge.Target);
                    entry.SetAttributeValue("Target", PresentationPartTarget(destination));
                }
                _parts.Add(WorksheetRelationshipsPath(target), raw);
            }
            if (comments is not null && !copiedComments)
                AddLocalPartRelationship(_package, target, PresentationPartTarget(comments), OfficeRelationship + "comments", "rIdComments", _parts);
        }

        private void RebaseNativeSlideIds(Guid id, XElement slide, XElement? notes)
        {
            var nodes = notes is null ? slide.Descendants() : slide.Descendants().Concat(notes.Descendants());
            var drawingIds = new Dictionary<Guid, Guid>();
            foreach (var element in nodes)
                if ((element.Name == DrawingCreationNamespace + "creationId" ||
                    element.Name.LocalName == "zmPr" && element.Name.NamespaceName.StartsWith(ZoomNamespacePrefix, StringComparison.Ordinal)) &&
                    Guid.TryParse((string?)element.Attribute("id"), out Guid previous) && previous != Guid.Empty)
                    drawingIds.TryAdd(previous, StableIds.From(id.ToString("N"), $"native-drawing:{previous:N}"));
            foreach (var attribute in nodes.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                if (Guid.TryParse(attribute.Value, out Guid original) && drawingIds.TryGetValue(original, out var replacement))
                    attribute.Value = ZoomGuid(replacement);

            foreach (var creation in slide.Descendants(SectionNamespace + "creationId"))
            {
                _creationIds ??= _layout.Slides.Values.Select(item => _package.Xml(item.Part))
                    .SelectMany(root => root.Descendants(SectionNamespace + "creationId"))
                    .Select(item => uint.TryParse((string?)item.Attribute("val"), NumberStyles.None, CultureInfo.InvariantCulture, out uint value)
                        ? value : 0u).ToHashSet();
                uint value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(id.ToByteArray());
                if (value == 0) value = 1;
                while (!_creationIds.Add(value)) value = value == uint.MaxValue ? 1 : value + 1;
                creation.SetAttributeValue("val", value);
            }
        }
    }

    private static void RemapCopiedSlideNumbers(XElement root, PresentationSlideOrderEdit order)
    {
        foreach (var element in root.Descendants().ToArray())
        {
            if (!TryNumberedSlideAction(element, out var action, out int index) || index >= order.Destinations.Length ||
                order.Destinations[index] == index) continue;
            int revised = order.Destinations[index];
            if (revised < 0)
            {
                if (!IsRemovablePresentationLink(element)) throw InvalidPresentationPatch();
                element.Remove();
            }
            else
                action!.Value = action.Value[..ShowJumpAction.Length] + (revised + 1).ToString(CultureInfo.InvariantCulture);
        }
    }
}
