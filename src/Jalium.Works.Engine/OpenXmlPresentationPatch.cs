using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static PresentationSourceShape InspectSourceShape(XElement native, uint id, SlideObject shape)
    {
        var transform = PresentationLocalTransform(native);
        bool canPosition = Child(transform, "off") is not null && Child(transform, "ext") is not null;
        var text = shape.Kind is SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse
            ? InspectPresentationText(Child(native, "txBody"), PresentationTextEdit.Paragraphs(shape)) : null;

        var cells = ImmutableArray<PresentationTextSource?>.Empty;
        if (shape.Table is { } table && SlideTableElement(native) is { } nativeTable)
        {
            var covered = table.MergeMap();
            var rows = Items(nativeTable, "tr").ToArray();
            var layouts = ImmutableArray.CreateBuilder<PresentationTextSource?>(table.RowCount * table.ColumnCount);
            for (int row = 0; row < table.RowCount; row++)
            {
                var rowCells = Items(rows[row], "tc").ToArray();
                for (int column = 0; column < table.ColumnCount; column++)
                {
                    var span = covered[row, column];
                    layouts.Add(span is { } merged && (merged.Top != row || merged.Left != column) ? null :
                        InspectPresentationText(Child(rowCells[column], "txBody"),
                            PresentationTextEdit.Paragraphs(table.Rows[row].Cells[column].Text)));
                }
            }
            cells = layouts.MoveToImmutable();
        }

        var properties = SlideNonVisualProperties(native);
        var click = Child(properties, "hlinkClick");
        bool actionEditable = properties is not null && (click is null || shape.ClickAction is { Kind: SlideActionKind.CustomShow } &&
            !click.HasElements && click.Attributes().All(attribute => attribute.IsNamespaceDeclaration || attribute.Name.LocalName is
                "id" or "action" or "tooltip" or "history"));
        return new(id, canPosition, text, cells, actionEditable)
        {
            EffectsEditable = SlideShapeEffects.HasContainer(shape) && shape.Effects?.RequiresSourcePackage != true &&
                native.Name.Namespace == P && native.Name.LocalName is "sp" or "pic" or "cxnSp" or "grpSp" &&
                native.Elements(P + (shape.Group is null ? "spPr" : "grpSpPr")).Count() == 1
        };
    }

    private static XElement? PresentationLocalTransform(XElement shape) => Child(shape, "xfrm") ??
        Child(Child(shape, shape.Name.LocalName == "grpSp" ? "grpSpPr" : "spPr"), "xfrm");

    private static IEnumerable<XElement> PresentationShapeElements(XElement? tree)
    {
        if (tree is null) yield break;
        foreach (var shape in tree.Elements().Where(element => element.Name.Namespace == tree.Name.Namespace))
        {
            yield return shape;
            if (shape.Name.LocalName == "grpSp")
                foreach (var child in PresentationShapeElements(shape)) yield return child;
        }
    }

    private static Dictionary<uint, XElement> UniquePresentationShapes(XElement? tree) => PresentationShapeElements(tree)
        .Select(element => (Element: element, Id: NativePresentationShapeId(element)))
        .Where(pair => pair.Id.HasValue).GroupBy(pair => pair.Id!.Value)
        .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Element);

    private static uint? NativePresentationShapeId(XElement shape) =>
        uint.TryParse(Attr(SlideNonVisualProperties(shape), "id"), NumberStyles.None, CultureInfo.InvariantCulture, out uint id) && id != 0
            ? id : null;

    private static IEnumerable<XElement> PresentationNotesBodies(XElement notes) => ChildrenDeep(notes, "sp")
        .Where(shape => Attr(SlideShapePlaceholder(shape), "type") == "body")
        .Select(shape => Child(shape, "txBody")).OfType<XElement>();

    private static PresentationTextSource? InspectPresentationText(XElement? body, ImmutableArray<string> expected)
    {
        var paragraphs = Items(body, "p").ToArray();
        if (paragraphs.Length == 0 || paragraphs.Length != expected.Length) return null;
        var blocked = ImmutableArray.CreateBuilder<int>();
        XElement? template = null;
        bool canResize = true;
        for (int index = 0; index < paragraphs.Length; index++)
        {
            var paragraph = paragraphs[index];
            if (DrawingLiteralRuns(paragraph) is not { } texts || DrawingLiteralText(texts) != expected[index])
            {
                blocked.Add(index);
                canResize = false;
                continue;
            }
            if (!canResize) continue;
            if (!CanCloneDrawingParagraph(paragraph))
            {
                canResize = false;
                continue;
            }
            if (paragraphs.Length == 1) continue;
            var empty = new XElement(paragraph);
            foreach (var text in DrawingLiteralRuns(empty)!) text.Value = "";
            if (template is null) template = empty;
            else canResize = XNode.DeepEquals(template, empty);
        }
        return blocked.Count == paragraphs.Length ? null : new(blocked.ToImmutable(), canResize);
    }

    private static bool CanCloneDrawingParagraph(XElement paragraph)
    {
        var ns = paragraph.Name.Namespace;
        return paragraph.DescendantsAndSelf().All(element => element.Name.Namespace == ns &&
            element.Name.LocalName is "p" or "pPr" or "r" or "t" or "rPr" or "endParaRPr" or "defRPr" or
                "latin" or "ea" or "cs" or "noFill" or "solidFill" or "srgbClr" or "schemeClr" or "buNone" &&
            element.Attributes().All(attribute => attribute.IsNamespaceDeclaration || attribute.Name == XNamespace.Xml + "space" ||
                attribute.Name.Namespace == XNamespace.None && attribute.Name.LocalName is
                    "algn" or "lvl" or "marL" or "marR" or "indent" or "rtl" or "fontAlgn" or "lang" or "altLang" or
                    "sz" or "b" or "i" or "u" or "strike" or "kern" or "cap" or "spc" or "baseline" or "dirty" or "noProof" or
                    "val" or "typeface" or "pitchFamily" or "charset" or "panose")) &&
            paragraph.DescendantNodes().All(node => node is XElement or XText);
    }

    private static XElement[]? DrawingLiteralRuns(XElement paragraph)
    {
        var ns = paragraph.Name.Namespace;
        if (ns != A && ns.NamespaceName != "http://purl.oclc.org/ooxml/drawingml/main") return null;
        var texts = new List<XElement>();
        foreach (var element in paragraph.Elements())
        {
            if (element.Name == ns + "pPr" || element.Name == ns + "endParaRPr") continue;
            if (element.Name != ns + "r" || element.Elements(ns + "t").Take(2).ToArray() is not [var text] ||
                text.Nodes().Any(node => node is not XText) ||
                element.Elements().Any(child => child.Name != ns + "t" && child.Name != ns + "rPr"))
                return null;
            texts.Add(text);
        }
        return texts.ToArray();
    }

    private static string DrawingLiteralText(IEnumerable<XElement> texts) =>
        string.Concat(texts.Select(text => text.Value)).ReplaceLineEndings("\n");

    internal static (byte[] Bytes, PresentationPackageLayout? Layout) PatchPresentation(byte[] bytes, PresentationPackageEdit edit,
        PresentationPackageLayout layout, CancellationToken token)
    {
        using var package = new PackageReader(bytes, token);
        if (package.HasPackageSignatures) throw InvalidPresentationPatch();
        var parts = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var binaries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var binaryEdits = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ImmutableDictionary<Guid, PresentationSourceSlide>.Builder? updatedSlides = null;
        string identities = PreservePackageIdentityScope(package, parts, "ppt/works-source-identities");
        var identityMap = PackageXml(package, parts, identities);
        var insertion = edit.Insertion is { } pageEdit ? new PresentationInsertionWriter(package, layout, pageEdit, identityMap, parts, binaries) : null;
        var showNumbers = edit.Shows is { } shows ? PatchCustomShows(package, parts, identities, shows, insertion?.Pages) : null;
        var orderSource = edit.SlideOrder is { } order
            ? PatchPresentationSlideOrder(package, parts, identityMap, layout, order, edit.Removal, insertion?.Pages) : layout.SlideOrder;
        if (edit.Removal is { } removal)
        {
            PatchRemovedPresentationParts(package, parts, removal, layout.MainPart, deleted);
            updatedSlides = layout.Slides.ToBuilder();
            foreach (var (id, slide) in layout.Slides)
                if (removal.Parts.Contains(slide.Part)) updatedSlides.Remove(id);
        }
        if (edit.Shows is { DefaultChanged: true })
            orderSource = orderSource with { Ranges = [.. orderSource.Ranges.Where(range => range.Container != "showPr")] };
        Dictionary<string, XElement>? identityEntries = null;
        foreach (var slide in edit.Slides)
        {
            token.ThrowIfCancellationRequested();
            if (slide.Hidden.HasValue || !slide.Shapes.IsEmpty || !slide.ShapeAppends.IsEmpty)
            {
                bool changesSlide = slide.Hidden.HasValue || !slide.ShapeAppends.IsEmpty || slide.Shapes.Any(shape => shape.ChangesSlide);
                var root = changesSlide ? PackageXml(package, parts, slide.Part) : package.Xml(slide.Part);
                if (slide.Hidden is { } hide) root.SetAttributeValue("show", hide ? "0" : "1");
                var tree = Child(Child(root, "cSld"), "spTree");
                var native = UniquePresentationShapes(tree);
                foreach (var shape in slide.Shapes)
                {
                    token.ThrowIfCancellationRequested();
                    if (!native.TryGetValue(shape.NativeId, out var element)) throw InvalidPresentationPatch();
                    PatchPresentationShape(element, shape, native, showNumbers, token);
                    if (shape.Diagram is { } diagram)
                        PatchDiagram(package, parts, slide.Part, slide.SlideIndex, element, identityMap, diagram);
                    if (shape.Chart is { } chart)
                    {
                        if (RelationshipId(SlideChartElement(element)) is not { } id ||
                            package.Related(slide.Part, "chart", id) != chart.Source.Part) throw InvalidPresentationPatch();
                        PatchOfficeChart(package, chart, parts, binaryEdits);
                    }
                }
                if (!slide.ShapeAppends.IsEmpty)
                {
                    var source = layout.Slides[slide.SlideId];
                    if (root.Name != P + "sld" || tree?.Name != P + "spTree" || source.ShapeAppendIndex is not { } start)
                        throw InvalidPresentationPatch();
                    var map = PackageXml(package, parts, identities);
                    var entries = identityEntries ??= map.Elements(Id + "object").Where(node => Attr(node, "key") is not null)
                        .ToDictionary(node => Attr(node, "key")!, StringComparer.Ordinal);
                    updatedSlides ??= layout.Slides.ToBuilder();
                    updatedSlides[slide.SlideId] = AppendPresentationShapes(tree, slide, source, start, package, parts, binaries, AddIdentity);

                    void AddIdentity(string key, Guid id)
                    {
                        if (entries.TryGetValue(key, out var existing))
                        {
                            existing.SetAttributeValue("id", id);
                            return;
                        }
                        var identity = new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", id));
                        map.Add(identity);
                        entries.Add(key, identity);
                    }
                }
            }

            if (slide.Notes is { } notes)
                PatchPresentationNoteText(PackageXml(package, parts, slide.NotesPart ?? throw InvalidPresentationPatch()), notes, token);
        }
        if (edit.Handout is { } handout) PatchHandoutMaster(package, parts, handout, token);
        var revisedSlides = updatedSlides?.ToImmutable() ?? layout.Slides;
        if (edit.Review is { } review)
        {
            var remember = PreparePresentationReviewIdentities(identityMap, review);
            var authors = PatchClassicPresentationReview(package, layout, review, parts, deleted, remember);
            WriteInsertedSlides(authors);
            if (review.Modern is { } modern)
                PatchModernPresentationReview(package, layout, revisedSlides, modern, insertion, parts, deleted, remember);
        }
        else WriteInsertedSlides(layout.Insertion.CommentAuthors);

        void WriteInsertedSlides(string? authors)
        {
            insertion?.Write(showNumbers ?? throw InvalidPresentationPatch(), edit.SlideOrder ?? throw InvalidPresentationPatch(), authors);
        }

        var revised = updatedSlides is null && ReferenceEquals(orderSource, layout.SlideOrder) ? null :
            layout with { Slides = revisedSlides, SlideOrder = orderSource };
        byte[] result = WritePatchedPackage(bytes, parts, deleted, token, binaryEdits: binaryEdits, binaryAdditions: binaries);
        if (insertion is not null || edit.Review is not null || edit.Slides.Any(page => page.Shapes.Any(shape => shape.Diagram is not null)))
        {
            using var saved = new PackageReader(result, token);
            _ = ReadPresentation(saved, layout.MainPart, saved.Xml(layout.MainPart), ImmutableArray.CreateBuilder<CompatibilityNotice>(), out var insertedLayout);
            return (result, insertedLayout ?? throw InvalidPresentationPatch());
        }
        if (edit.Removal is not null || edit.Handout is not null || edit.Shows is not null ||
            edit.Slides.Any(slide => !slide.ShapeAppends.IsEmpty))
        {
            using var saved = new PackageReader(result, token);
            var current = revised ?? layout;
            var slideParts = current.Slides.ToDictionary(item => item.Value.Part, item => item.Key, StringComparer.OrdinalIgnoreCase);
            orderSource = orderSource with
            {
                Removal = InspectPresentationSlideRemoval(saved, current.MainPart, saved.Xml(current.MainPart), slideParts,
                    orderSource.Removal.OpaqueShows)
            };
            revised = current with { SlideOrder = orderSource };
        }
        return (result, revised);
    }

    private static void PatchPresentationNoteText(XElement root, PresentationTextEdit notes, CancellationToken token)
    {
        if (PresentationNotesBodies(root).Take(2).ToArray() is not [var body]) throw InvalidPresentationPatch();
        PatchDrawingTextBody(body, notes, token);
    }

    private static void PatchPresentationShape(XElement element, PresentationShapeEdit shape, IReadOnlyDictionary<uint, XElement> native,
        IReadOnlyDictionary<Guid, uint>? showNumbers, CancellationToken token)
    {
        if (shape.Text is { } text) PatchDrawingTextBody(Child(element, "txBody"), text, token);
        if (!shape.Cells.IsEmpty) PatchPresentationCells(element, shape.Cells, token);
        if (shape.Position is { } position) PatchPresentationTransform(element, position);
        if (shape.Effects is { } edit)
        {
            var properties = element.Element(P + (element.Name == P + "grpSp" ? "grpSpPr" : "spPr"))
                ?? throw InvalidPresentationPatch();
            SlideShapeEffects.Patch(properties, edit.Value);
        }
        if (shape.Connector is { } connector) PatchPresentationConnector(element, connector, native);
        if (shape.AlternativeText is { } description)
            (SlideNonVisualProperties(element) ?? throw InvalidPresentationPatch()).SetAttributeValue("descr", description);
        if (shape.Name is not null || shape.Hidden is not null)
        {
            var properties = SlideNonVisualProperties(element) ?? throw InvalidPresentationPatch();
            if (shape.Name is { } name) WriteShapeName(properties, name, replaceDefault: true);
            if (shape.Hidden is { } hidden) properties.SetAttributeValue("hidden", hidden ? "1" : null);
        }
        if (shape.CustomShowAction is { } action)
            PatchCustomShowAction(element, action.Action, showNumbers ?? throw InvalidPresentationPatch());
    }

    private static PresentationSourceSlide AppendPresentationShapes(XElement tree, PresentationSlideEdit edit,
        PresentationSourceSlide source, int shapeIndex, PackageReader package, Dictionary<string, XElement> parts,
        Dictionary<string, byte[]> binaries, Action<string, Guid> identity)
    {
        var used = tree.Descendants(P + "cNvPr").Select(node => Integer(Attr(node, "id"), 0)).ToHashSet();
        int next = 2;
        var numbers = new Dictionary<Guid, int>();
        foreach (var item in SlideObjectTree.All(edit.ShapeAppends))
        {
            while (!used.Add(next)) next++;
            numbers.Add(item.Id, next++);
        }
        var extension = tree.Element(P + "extLst");
        var sources = source.Shapes.ToBuilder();
        foreach (var item in edit.ShapeAppends)
        {
            var element = Write(item);
            if (extension is not null) extension.AddBeforeSelf(element);
            else tree.Add(element);
        }
        return source with { Shapes = sources.ToImmutable(), ShapeAppendIndex = shapeIndex };

        XElement Write(SlideObject item)
        {
            package.CheckCancellation();
            int number = numbers[item.Id];
            identity($"slide:{edit.SlideIndex}:shape:{shapeIndex++}", item.Id);
            OfficeChartPackageSource? chartSource = null;
            XElement element = item.Group is { } group ? WriteGroup(item, group, number, null, group.Children.Select(Write))
                : item.Chart is { } chart ? WriteSlideChartFrame(item, number,
                    AppendOfficeChart(package, edit.Part, "ppt", item.Id, chart, parts, binaries, out chartSource))
                : item.Table is { } table ? WriteSlideTable(item, table, number, action: null, pictures: null)
                : item.Connector is { } connector ? WritePresentationConnector(item, connector, number, null, numbers)
                : WriteSlideObject(item, number);
            WriteShapeAccessibility(element, item);
            sources.Add(item.Id, InspectSourceShape(element, (uint)number, item) with
            {
                ConnectorEditable = item.Connector is not null,
                NativeConnectionSites = HasNativeConnectionSites(element, item.Kind),
                ChartSource = chartSource
            });
            return element;
        }
    }

    private static void PatchPresentationCells(XElement element, ImmutableArray<PresentationCellEdit> changes, CancellationToken token)
    {
        var rows = Items(SlideTableElement(element), "tr").ToArray();
        foreach (var row in changes.GroupBy(change => change.Row))
        {
            var cells = Items(rows[row.Key], "tc").ToArray();
            foreach (var cell in row)
                PatchDrawingTextBody(Child(cells[cell.Column], "txBody"), cell.Text, token);
        }
    }

    private static void PatchPresentationTransform(XElement element, PresentationShapeTransform move)
    {
        var transform = PresentationLocalTransform(element) ?? throw InvalidPresentationPatch();
        var before = move.Before;
        var after = move.After;
        var offset = Child(transform, "off") ?? throw InvalidPresentationPatch();
        var extent = Child(transform, "ext") ?? throw InvalidPresentationPatch();
        if (before.Bounds.X != after.Bounds.X) offset.SetAttributeValue("x", Emu(after.Bounds.X));
        if (before.Bounds.Y != after.Bounds.Y) offset.SetAttributeValue("y", Emu(after.Bounds.Y));
        if (before.Bounds.Width != after.Bounds.Width) extent.SetAttributeValue("cx", Emu(after.Bounds.Width));
        if (before.Bounds.Height != after.Bounds.Height) extent.SetAttributeValue("cy", Emu(after.Bounds.Height));
        if (before.Rotation != after.Rotation) transform.SetAttributeValue("rot", (long)Math.Round(after.Rotation * 60_000));
        if (before.FlipHorizontal != after.FlipHorizontal) transform.SetAttributeValue("flipH", after.FlipHorizontal ? "1" : "0");
        if (before.FlipVertical != after.FlipVertical) transform.SetAttributeValue("flipV", after.FlipVertical ? "1" : "0");
    }

    private static void PatchDrawingTextBody(XElement? body, PresentationTextEdit edit, CancellationToken token)
    {
        var paragraphs = Items(body, "p").ToArray();
        if (paragraphs.Length != edit.Before.Length || paragraphs.Length == 0 || edit.After.IsEmpty) throw InvalidPresentationPatch();
        XElement? template = edit.After.Length > paragraphs.Length ? new XElement(paragraphs[^1]) : null;
        for (int index = 0; index < Math.Min(paragraphs.Length, edit.After.Length); index++)
        {
            token.ThrowIfCancellationRequested();
            if (edit.Before[index] != edit.After[index])
                SetDrawingParagraphText(paragraphs[index], edit.Before[index], edit.After[index]);
        }
        if (template is not null)
        {
            for (int index = paragraphs.Length; index < edit.After.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var added = new XElement(template);
                SetDrawingParagraphText(added, edit.Before[^1], edit.After[index]);
                paragraphs[^1].AddAfterSelf(added);
                paragraphs[^1] = added;
            }
        }
        for (int index = edit.After.Length; index < paragraphs.Length; index++)
            paragraphs[index].Remove();
    }

    private static void SetDrawingParagraphText(XElement paragraph, string before, string after)
    {
        var texts = DrawingLiteralRuns(paragraph) ?? throw InvalidPresentationPatch();
        if (DrawingLiteralText(texts) != before) throw InvalidPresentationPatch();
        if (texts.Length == 0)
        {
            if (after.Length == 0) return;
            var ns = paragraph.Name.Namespace;
            var run = new XElement(ns + "r", new XElement(ns + "t", after));
            if (paragraph.Element(ns + "endParaRPr") is { } ending) ending.AddBeforeSelf(run);
            else paragraph.Add(run);
        }
        else ReplacePackageTextRuns(texts, before, after);
    }

    private static InvalidDataException InvalidPresentationPatch() => new("原生演示部件与保存预览不一致。");
}
