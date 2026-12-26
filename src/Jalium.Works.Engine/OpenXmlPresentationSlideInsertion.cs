using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string ReservedSlideIdPrefix = "presentation-native-slide:";

    private static PresentationSlideInsertionSource InspectPresentationSlideInsertion(PackageReader package, string part, XElement main,
        ImmutableDictionary<Guid, string> layouts, string? defaultLayout, string? notesMaster)
    {
        var relations = package.RelationshipTypes(part);
        var authors = package.Related(part, "commentAuthors");
        bool notesEditable = notesMaster is null
            ? main.Element(P + "notesMasterIdLst") is null && !relations.Contains("notesMaster")
            : relations.Count(type => type == "notesMaster") == 1 && package.TryXml(notesMaster)?.Name == P + "notesMaster";
        bool commentsEditable = authors is null
            ? !relations.Contains("commentAuthors") && package.Related(part, ModernReviewRelationship + "authors") is null
            : relations.Count(type => type == "commentAuthors") == 1 && package.TryXml(authors)?.Name == P + "cmAuthorLst";
        return new(main.Name == P + "presentation", layouts, defaultLayout, notesMaster, notesEditable, authors, commentsEditable);
    }

    private sealed record AttachedPresentationSlide(string Part, string Relationship, uint NativeId);

    private sealed partial class PresentationInsertionWriter
    {
        private const string DonorMain = "ppt/presentation.xml";
        private const string DonorNotesMaster = "ppt/notesMasters/notesMaster1.xml";
        private const string DonorAuthors = "ppt/commentAuthors.xml";
        private readonly PackageReader _package;
        private readonly PresentationPackageLayout _layout;
        private readonly PresentationSlideInsertion _edit;
        private readonly XElement _identities;
        private readonly Dictionary<string, XElement> _parts;
        private readonly Dictionary<string, byte[]> _binaries;
        private readonly XElement _types;
        private readonly HashSet<string> _reserved;
        private readonly Dictionary<string, string> _targets = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _pending = new();
        private readonly Dictionary<string, string> _slideLayouts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, uint> _native = new();

        internal Dictionary<Guid, AttachedPresentationSlide> Pages { get; } = [];

        internal PresentationInsertionWriter(PackageReader package, PresentationPackageLayout layout, PresentationSlideInsertion edit,
            XElement identities, Dictionary<string, XElement> parts, Dictionary<string, byte[]> binaries)
        {
            _package = package;
            _layout = layout;
            _edit = edit;
            _identities = identities;
            _parts = parts;
            _binaries = binaries;
            _types = PackageXml(package, parts, "[Content_Types].xml");
            _reserved = package.PartNames.Concat(parts.Keys).Concat(binaries.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in _types.Elements(Types + "Override"))
                if (Attr(item, "PartName") is { } name) _reserved.Add(Uri.UnescapeDataString(name.TrimStart('/')));

            var main = package.Xml(layout.MainPart);
            var numbers = new Dictionary<Guid, uint>();
            var byPart = layout.Slides.ToDictionary(item => item.Value.Part, item => item.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in Items(Child(main, "sldIdLst"), "sldId"))
            {
                if (RelationshipId(entry) is not { } relationship || package.Related(layout.MainPart, "slide", relationship) is not { } slidePart ||
                    !byPart.TryGetValue(slidePart, out var id) || !TryPresentationSlideId(entry, out uint nativeId)) throw InvalidPresentationPatch();
                numbers.Add(id, nativeId);
            }
            var used = numbers.Values.ToHashSet();
            foreach (var entry in identities.Elements(Id + "object"))
                if (Attr(entry, "key") is { } key && key.StartsWith(ReservedSlideIdPrefix, StringComparison.Ordinal) &&
                    uint.TryParse(key.AsSpan(ReservedSlideIdPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out uint previous))
                    used.Add(previous);
            used.UnionWith(layout.SlideOrder.UnresolvedSlideZooms);

            var additions = edit.Pages.ToDictionary(page => page.Id);
            uint next = used.Count == 0 || used.Max() >= int.MaxValue ? 256 : used.Max() + 1;
            for (int index = 0; index < edit.Document.Slides.Length; index++)
            {
                Guid slide = edit.Document.Slides[index].Id;
                string donor = $"ppt/slides/slide{index + 1}.xml";
                if (!additions.TryGetValue(slide, out var added))
                {
                    _targets.Add(donor, layout.Slides[slide].Part);
                    _native.Add(NativePresentationSlideId(index + 1), numbers[slide]);
                    continue;
                }
                while (!used.Add(next)) next = next == int.MaxValue ? 256 : next + 1;
                string target;
                if (added.Copy is null)
                {
                    target = Allocate(donor);
                    _slideLayouts.Add(donor, added.Layout);
                }
                else
                    _targets.Add(donor, target = Reserve(donor));
                string relationship = AddLocalPartRelationship(package, layout.MainPart, PresentationPartTarget(target),
                    OfficeRelationship + "slide", "rIdWorksSlide", parts);
                Pages.Add(slide, new(target, relationship, next));
                _native.Add(NativePresentationSlideId(index + 1), next);
            }
        }

        internal void Write(IReadOnlyDictionary<Guid, uint> showNumbers, PresentationSlideOrderEdit order, string? commentAuthors)
        {
            var plan = _edit.Document;
            bool needsNotes = _edit.Pages.Any(page => page.Copy is null && plan.Slides[page.Index].Notes.Length != 0);
            var copiedComments = new Dictionary<Guid, string>();
            using var stream = new MemoryStream();
            using (var writer = new PackageWriter(stream, plan.Id, _package.Cancellation))
            {
                var visuals = new SlideVisualWriter(writer, plan);
                var pageNumbers = plan.Slides.Select((slide, index) => (slide.Id, Number: index + 1)).ToDictionary(item => item.Id, item => item.Number);
                var slides = new PresentationSlideWriter(writer, plan, visuals, pageNumbers, showNumbers);
                var mainRelationships = new List<(string Id, string Type, string Target)>();
                foreach (var page in _edit.Pages)
                {
                    var slide = plan.Slides[page.Index];
                    if (page.Copy is null)
                        slides.Write(slide, page.Index, "../slideLayouts/slideLayout1.xml");
                    else if (slides.WriteCopiedSlideComments(slide, page.Index) is { } comments)
                        copiedComments.Add(page.Id, comments);
                }
                if (needsNotes && _layout.Insertion.NotesMaster is null)
                    WritePrintMaster(writer, plan, plan.NotesMaster, true, "theme2.xml", visuals, mainRelationships);
                slides.WriteAuthors(mainRelationships);
                writer.Main(DonorMain, DeckMime + "presentation.main+xml", new XElement(P + "presentation"));
                writer.Relationships(DonorMain, mainRelationships.ToArray());
                writer.Complete(markAsFinal: false);
            }
            using var donor = new PackageReader(stream.ToArray(), _package.Cancellation);
            if (needsNotes)
            {
                if (_layout.Insertion.NotesMaster is { } existing)
                    _targets.Add(DonorNotesMaster, existing);
                else
                {
                    string target = Allocate(DonorNotesMaster);
                    var id = AddLocalPartRelationship(_package, _layout.MainPart, PresentationPartTarget(target), OfficeRelationship + "notesMaster",
                        "rIdWorksNotesMaster", _parts);
                    var main = PackageXml(_package, _parts, _layout.MainPart);
                    InsertShowElement(main, new XElement(P + "notesMasterIdLst", new XElement(P + "notesMasterId", new XAttribute(R + "id", id))),
                        "handoutMasterIdLst", "sldIdLst", "sldSz", "notesSz");
                }
            }
            var authors = MergeAuthors(donor, commentAuthors);
            foreach (var page in donor.Xml(donor.IdentityPart ?? throw InvalidPresentationPatch()).Elements(Id + "object"))
                if (Attr(page, "key") is { } key && PresentationSlideOrderEdit.IsSlideIdentity(key))
                    _identities.Add(new XElement(page));
            foreach (var page in _edit.Pages)
                if (page.Copy is { } copy)
                    WriteNativeCopy(page.Id, copy, order, showNumbers,
                        copiedComments.TryGetValue(page.Id, out var comments) ? Allocate(comments) : null);

            while (_pending.TryDequeue(out var from))
            {
                _package.CheckCancellation();
                string target = _targets[from];
                string type = donor.ContentTypeOf(from) ?? throw InvalidPresentationPatch();
                _types.Add(new XElement(Types + "Override", new XAttribute("PartName", PresentationPartTarget(target)), new XAttribute("ContentType", type)));
                if (_slideLayouts.ContainsKey(from))
                {
                    var slide = donor.Xml(from);
                    foreach (var zoom in slide.Descendants(SlideZoomNamespace + "sldZmObj"))
                        if (int.TryParse(Attr(zoom, "sldId"), NumberStyles.None, CultureInfo.InvariantCulture, out int id) &&
                            _native.TryGetValue(id, out uint nativeId)) zoom.SetAttributeValue("sldId", nativeId);
                    _parts.Add(target, slide);
                }
                else if (authors.Count != 0 && type == DeckMime + "comments+xml")
                {
                    var comments = donor.Xml(from);
                    foreach (var item in comments.Descendants().Where(item => item.Name == P + "cm" || item.Name == ClassicThreadNamespace + "parentCm"))
                        if (Attr(item, "authorId") is { } id && authors.TryGetValue(id, out uint assigned)) item.SetAttributeValue("authorId", assigned);
                    _parts.Add(target, comments);
                }
                else
                    _binaries.Add(target, donor.ReadEmbeddedPart(from, (int)PackageReader.MaximumPatchedPartBytes));

                var relationships = donor.DrawingRelationships(from);
                if (!relationships.IsEmpty)
                    _parts.Add(WorksheetRelationshipsPath(target), new XElement(Relations + "Relationships", relationships.Select(edge =>
                        new XElement(Relations + "Relationship", new XAttribute("Id", edge.Id), new XAttribute("Type", edge.Type),
                            new XAttribute("Target", edge.External ? edge.Target : PresentationPartTarget(
                                IsOfficeRelationship(edge.Type, "slideLayout") ? _slideLayouts[from] : Allocate(edge.Target))),
                            edge.External ? new XAttribute("TargetMode", "External") : null))));
            }
        }

        internal PresentationModernReviewPageSource ModernPage(Guid id)
        {
            var page = Pages[id];
            var slide = _parts[page.Part];
            var drawings = ImmutableDictionary.CreateBuilder<Guid, PresentationModernDrawingAnchor>();
            var targets = _edit.ModernPages[id].Drawings;
            if (!targets.IsEmpty)
            {
                var shapes = UniquePresentationShapes(Child(Child(slide, "cSld"), "spTree"));
                foreach (var (objectId, nativeId) in targets)
                {
                    if (!shapes.TryGetValue(nativeId, out var shape) || ModernDrawingAnchor(shape, nativeId) is not { } drawing)
                        throw InvalidPresentationPatch();
                    drawings.Add(objectId, drawing);
                }
            }
            return new(null, null, page.NativeId, ModernSlideCreationId(slide), true, false, drawings.ToImmutable(),
                ImmutableDictionary<Guid, PresentationModernCommentBinding>.Empty, []);
        }

        private Dictionary<string, uint> MergeAuthors(PackageReader donor, string? commentAuthors)
        {
            var ids = new Dictionary<string, uint>(StringComparer.Ordinal);
            if (!donor.ContainsPart(DonorAuthors)) return ids;
            if (commentAuthors is not { } existing)
            {
                AddLocalPartRelationship(_package, _layout.MainPart, PresentationPartTarget(Allocate(DonorAuthors)), OfficeRelationship + "commentAuthors",
                    "rIdWorksCommentAuthors", _parts);
                return ids;
            }
            var target = PackageXml(_package, _parts, existing);
            var used = target.Elements(P + "cmAuthor").Select(item =>
                uint.TryParse(Attr(item, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out uint id) ? id : uint.MaxValue).ToHashSet();
            uint next = 0;
            foreach (var author in donor.Xml(DonorAuthors).Elements(P + "cmAuthor"))
            {
                while (!used.Add(next)) next++;
                ids.Add(Attr(author, "id") ?? throw InvalidPresentationPatch(), next);
                author.SetAttributeValue("id", next);
                target.Add(author);
            }
            return ids;
        }

        private string Allocate(string from)
        {
            if (_targets.TryGetValue(from, out var target)) return target;
            target = Reserve(from);
            _targets.Add(from, target);
            _pending.Enqueue(from);
            return target;
        }

        private string Reserve(string from)
        {
            string target = from;
            int extension = from.LastIndexOf('.');
            if (extension <= from.LastIndexOf('/')) extension = from.Length;
            for (int suffix = 1; Occupied(target) || Occupied(WorksheetRelationshipsPath(target)); suffix++)
                target = from[..extension] + "-works" + suffix.ToString(CultureInfo.InvariantCulture) + from[extension..];
            _reserved.Add(target);
            _reserved.Add(WorksheetRelationshipsPath(target));
            return target;
        }

        private bool Occupied(string part) => _reserved.Contains(part) || _parts.ContainsKey(part) || _binaries.ContainsKey(part);
    }

    private static string PresentationPartTarget(string path) =>
        "/" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
}
