using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static PresentationPageSize? ReadNotesPaper(XElement presentation)
    {
        var element = Child(presentation, "notesSz");
        var size = new PresentationPageSize(Number(Attr(element, "cx")) / EmuPerPoint, Number(Attr(element, "cy")) / EmuPerPoint);
        return size.IsValid && size != PresentationDocument.DefaultNotesPaper ? size : null;
    }

    private static string PrintParagraph(XElement paragraph) =>
        string.Concat(paragraph.Elements().Select(element => element.Name.LocalName switch
        {
            "r" or "fld" => Child(element, "t")?.Value,
            "br" => "\n",
            _ => null
        }));

    private sealed partial class PresentationDesignReader
    {
        internal PresentationPrintMaster? PrintMaster(string? path, bool notes)
        {
            if (path is null) return null;
            if (Part(path) is not { } root || root.Name.LocalName != (notes ? "notesMaster" : "handoutMaster"))
            {
                Limited = true;
                return null;
            }

            var content = Child(root, "cSld");
            var settings = Child(root, "hf");
            var map = ReadMap(Child(root, "clrMap"));
            var theme = (_package.Related(path, "theme") is { } themePath ? ReadTheme(themePath) : null)
                ?? new SlideThemeDesign(Guid.Empty, "", SlideDesignProjection.DefaultColors);
            var placeholders = (Child(content, "spTree")?.Elements() ?? [])
                .Where(shape => SlideShapePlaceholder(shape) is not null)
                .GroupBy(shape => Attr(SlideShapePlaceholder(shape), "type") ?? "")
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            Limited |= placeholders.Values.Any(group => group.Length != 1) ||
                placeholders.Keys.Any(type => type is not ("hdr" or "ftr" or "dt" or "sldNum") && !(notes && type is "body" or "sldImg")) ||
                root.Elements().Any(element => element.Name.LocalName is not ("cSld" or "clrMap" or "hf" or "notesStyle"));

            var decorations = Artwork(content, path);
            var master = new PresentationPrintMaster
            {
                Background = Resolve(Background(content)),
                Header = ReadField("hdr"),
                Footer = ReadField("ftr"),
                Date = ReadField("dt"),
                PageNumber = ReadField("sldNum"),
                SlideFrame = notes ? Bounds(Place("sldImg")) : null,
                NotesBody = notes ? ReadField("body") : null,
                Artwork = [.. decorations.Select(ResolveArtwork)]
            };
            return master == new PresentationPrintMaster() ? null : master;

            XElement? Place(string type) => placeholders.GetValueOrDefault(type)?.FirstOrDefault();
            LogicalBounds? Bounds(XElement? shape)
            {
                var bounds = ReadBounds(Child(Child(shape, "spPr"), "xfrm"));
                if (PresentationPrintMaster.ValidBounds(bounds)) return bounds;
                Limited = true;
                return null;
            }
            string? Resolve(SlidePaint? paint) => SlideDesignProjection.ResolveColor(paint, theme, map);

            PresentationMasterText? ReadField(string kind)
            {
                var shape = Place(kind);
                bool visible = Attr(settings, kind) is not ("0" or "false");
                if (shape is null)
                    return kind == "sldNum" && !visible ? new(Visible: false) : null;
                var body = Child(shape, "txBody");
                var first = Items(body, "p").FirstOrDefault();
                var paragraph = Child(first, "pPr") ?? SlideTextDefaultParagraph(body) ?? Child(Child(body, "lstStyle"), "lvl1pPr")
                    ?? (kind == "body" ? Child(Child(root, "notesStyle"), "lvl1pPr") : null);
                var inline = Child(first?.Elements().FirstOrDefault(element => element.Name.LocalName is "r" or "fld"), "rPr");
                var defaults = Child(paragraph, "defRPr");
                string text = kind is "body" or "sldNum" ? "" : string.Join('\n', Items(body, "p").Select(PrintParagraph));
                if (text.Length > 8192)
                {
                    Limited = true;
                    return null;
                }
                string? Font(string slot)
                {
                    string? font = Typeface(Child(inline, slot)) ?? Typeface(Child(defaults, slot));
                    return SlideDesignProjection.ResolveFont(font, theme);
                }
                string? Format(string name) => Attr(inline, name) ?? Attr(defaults, name);
                return new(text, visible)
                {
                    Bounds = Bounds(shape),
                    PointSize = Math.Clamp(Number(Format("sz"), kind == "body" ? 1200 : 1100) / 100, 1, 400),
                    FontFamily = Font("latin"),
                    EastAsianFont = Font("ea"),
                    Color = Resolve(Paint(inline) ?? Paint(defaults)),
                    Alignment = ReadSlideTextAlignment(Attr(paragraph, "algn")) ??
                        (kind is "dt" or "sldNum" ? ParagraphAlignment.Right : ParagraphAlignment.Left),
                    Bold = Format("b") is "1" or "true",
                    Italic = Format("i") is "1" or "true",
                    AutomaticDate = kind == "dt" && ChildrenDeep(body, "fld")
                        .Any(field => Attr(field, "type")?.StartsWith("datetime", StringComparison.OrdinalIgnoreCase) == true)
                };
            }

            SlideObject ResolveArtwork(SlideObject item)
            {
                if (item.Design is not { } style) return item;
                var box = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
                return item with
                {
                    Design = null,
                    Color = Resolve(style.TextColor) ?? item.Color,
                    Fill = style.Fill is null ? item.Fill : Resolve(style.Fill),
                    Stroke = style.Line is null ? item.Stroke : Resolve(style.Line),
                    TextBox = box with
                    {
                        LatinFont = SlideDesignProjection.ResolveFont(style.LatinFont ?? box.LatinFont, theme),
                        EastAsianFont = SlideDesignProjection.ResolveFont(style.EastAsianFont ?? box.EastAsianFont, theme)
                    }
                };
            }
        }
    }

    private static void WritePrintMaster(PackageWriter package, PresentationDocument document, PresentationPrintMaster? master,
        bool notes, string theme, SlideVisualWriter visuals, List<(string Id, string Type, string Target)> presentationRelationships)
    {
        string kind = notes ? "notesMaster" : "handoutMaster";
        string id = notes ? "rIdNotes" : "rIdHandout";
        string local = $"{kind}s/{kind}1.xml";
        string part = "ppt/" + local;
        presentationRelationships.Add((id, kind, local));
        var relationships = new List<(string Id, string Type, string Target)> { ("rIdTheme", "theme", "../theme/" + theme) };
        var content = CommonSlide(Shapes(), master?.Background);
        package.Add(part, new XElement(P + kind, DeckNamespaces(), content, ColorMap(), master is null ? null : PrintMasterVisibility(master)),
            DeckMime + kind + "+xml");
        package.Relationships(part, relationships.ToArray());
        package.Add("ppt/theme/" + theme, DeckTheme(), ThemeMime);

        IEnumerable<XElement> Shapes()
        {
            if (master is null) yield break;
            int next = 2;
            foreach (var item in master.Artwork)
            {
                package.Identity(ArtworkKey(part, next - 2), item.Id);
                int index = next++;
                yield return item.Visual is { } visual ? visuals.Write(item, visual, index, null, relationships) :
                    item.AssetId is not null ? WriteRasterPicture(package, item, document.Assets, index, null, relationships) :
                    WriteSlideObject(item, index);
            }
            var paper = document.NotesPaper ?? PresentationDocument.DefaultNotesPaper;
            if (master.Header is { } header) yield return WritePrintMasterField(WithPrintFieldBounds(header, "hdr", paper), "hdr", next++);
            if (master.Footer is { } footer) yield return WritePrintMasterField(WithPrintFieldBounds(footer, "ftr", paper), "ftr", next++);
            if (master.Date is { } date) yield return WritePrintMasterField(WithPrintFieldBounds(date, "dt", paper), "dt", next++);
            if (master.PageNumber is not null || !notes)
                yield return WritePrintMasterField(WithPrintFieldBounds(master.PageNumber ?? new() { PointSize = 9 }, "sldNum", paper), "sldNum", next++);
            if (!notes) yield break;
            if (master.SlideFrame is { } slide)
                yield return WriteTemplatePlaceholder(new((uint)next, "sldImg", new(Bounds: slide)), next++ - 2);
            if (master.NotesBody is { } body) yield return WritePrintMasterField(body with { Text = "" }, "body", next);
        }
    }

    private static void PatchHandoutMaster(PackageReader package, Dictionary<string, XElement> parts, PresentationHandoutEdit edit, CancellationToken token)
    {
        var main = PackageXml(package, parts, edit.MainPart);
        string? existing = package.Related(edit.MainPart, "handoutMaster");
        XElement root;
        if (existing is null)
        {
            if (main.Name != P + "presentation" || Child(main, "handoutMasterIdLst") is not null)
                throw InvalidPresentationPatch();

            string path = AttachLocalXmlPart(package, edit.MainPart, "handoutMasters/worksHandoutMaster",
                OfficeRelationship + "handoutMaster", DeckMime + "handoutMaster+xml", "rIdWorksHandout", parts, out string id);
            string theme = AttachLocalXmlPart(package, path, "worksHandoutTheme", OfficeRelationship + "theme",
                ThemeMime, "rIdTheme", parts, out _);
            parts.Add(theme, DeckTheme());
            root = new(P + "handoutMaster", DeckNamespaces(), CommonSlide([]), ColorMap());
            parts.Add(path, root);
            var list = new XElement(P + "handoutMasterIdLst", new XElement(P + "handoutMasterId", new XAttribute(R + "id", id)));
            if (main.Elements().FirstOrDefault(item => item.Name.LocalName is not ("sldMasterIdLst" or "notesMasterIdLst")) is { } after)
                after.AddBeforeSelf(list);
            else main.Add(list);
        }
        else root = PackageXml(package, parts, existing);

        if (root.Name != P + "handoutMaster" || Child(root, "cSld") is not { } content ||
            Child(content, "spTree") is not { } tree || Child(root, "clrMap") is not { } map)
            throw InvalidPresentationPatch();

        var previous = edit.Before;
        var current = edit.After;
        var paper = ReadNotesPaper(main) ?? PresentationDocument.DefaultNotesPaper;
        if (previous.Background != current.Background)
        {
            Child(content, "bg")?.Remove();
            if (Child(CommonSlide([], current.Background), "bg") is { } fill) content.AddFirst(fill);
        }
        var flags = Child(root, "hf");
        if (flags is null)
        {
            flags = new(P + "hf");
            map.AddAfterSelf(flags);
        }

        uint next = PresentationShapeElements(tree).Select(NativePresentationShapeId).OfType<uint>().DefaultIfEmpty(1u).Max();
        Apply("hdr", previous.Header, current.Header);
        Apply("ftr", previous.Footer, current.Footer);
        Apply("dt", previous.Date, current.Date);
        Apply("sldNum", previous.PageNumber, current.PageNumber);

        void Apply(string kind, PresentationMasterText? before, PresentationMasterText? after)
        {
            if (before == after && !(existing is null && kind == "sldNum")) return;
            flags.SetAttributeValue(kind, (after?.Visible ?? (kind == "sldNum")) ? "1" : "0");
            var old = tree.Elements().FirstOrDefault(shape => Attr(SlideShapePlaceholder(shape), "type") == kind);
            if (old is not null && before is not null && after == before with { Visible = after?.Visible ?? false })
                return;

            var field = after ?? (kind == "sldNum" ? new PresentationMasterText { PointSize = 9 } : null);
            if (field is null)
            {
                old?.Remove();
                return;
            }
            uint id = old is null ? checked(++next) : NativePresentationShapeId(old) ?? throw InvalidPresentationPatch();
            if (id > int.MaxValue) throw InvalidPresentationPatch();
            var shape = WritePrintMasterField(WithPrintFieldBounds(field, kind, paper), kind, (int)id);
            if (old is null)
            {
                if (Child(tree, "extLst") is { } extensions) extensions.AddBeforeSelf(shape);
                else tree.Add(shape);
                return;
            }
            if (before is not null && field == before with { Text = field.Text, AutomaticDate = field.AutomaticDate, Visible = field.Visible } &&
                Child(old, "txBody") is { } oldBody && Child(shape, "txBody") is { } newBody)
            {
                var oldText = PresentationTextEdit.Paragraphs(before.Text);
                var updatedText = PresentationTextEdit.Paragraphs(field.Text);
                if (!before.AutomaticDate && !field.AutomaticDate &&
                    InspectPresentationText(oldBody, oldText) is { } nativeText &&
                    nativeText.TryEdit(oldText, updatedText, out var text))
                {
                    if (text is not null) PatchDrawingTextBody(oldBody, text, token);
                }
                else oldBody.ReplaceWith(newBody);
            }
            else old.ReplaceWith(shape);
        }
    }

    private static PresentationMasterText WithPrintFieldBounds(PresentationMasterText field, string kind, PresentationPageSize paper)
    {
        if (field.Bounds is not null) return field;
        double inset = Math.Min(24, Math.Min(paper.Width, paper.Height) / 18);
        double half = (paper.Width - inset * 2 - 8) / 2;
        bool right = kind is "dt" or "sldNum";
        return field with
        {
            Bounds = new(right ? paper.Width - inset - half : inset,
                kind is "hdr" or "dt" ? inset : paper.Height - inset - 17, half, 17),
            Alignment = right ? ParagraphAlignment.Right : field.Alignment
        };
    }

    private static XElement PrintMasterVisibility(PresentationPrintMaster master) => new(P + "hf",
        new XAttribute("hdr", master.Header?.Visible == true ? 1 : 0), new XAttribute("ftr", master.Footer?.Visible == true ? 1 : 0),
        new XAttribute("dt", master.Date?.Visible == true ? 1 : 0), new XAttribute("sldNum", master.PageNumber?.Visible == false ? 0 : 1));

    private static XElement WritePrintMasterField(PresentationMasterText field, string kind, int id)
    {
        var bounds = field.Bounds ?? new LogicalBounds(0, 0, 1, 1);
        var item = new SlideObject(Guid.Empty, SlideObjectKind.Text, bounds, field.Text, field.PointSize,
            field.Color ?? "#263640", Bold: field.Bold, Alignment: field.Alignment)
        {
            Design = new((uint)(id - 2), kind),
            TextBox = new(LatinFont: field.FontFamily, EastAsianFont: field.EastAsianFont)
        };
        var shape = WriteSlideObject(item, id);
        if (field.Bounds is null) Child(Child(shape, "spPr"), "xfrm")?.Remove();
        if (field.Italic)
            foreach (var properties in ChildrenDeep(shape, "rPr")) properties.SetAttributeValue("i", "1");
        string? type = kind == "sldNum" ? "slidenum" : kind == "dt" && field.AutomaticDate ? "datetime1" : null;
        if (type is not null && ChildrenDeep(shape, "r").FirstOrDefault() is { } run)
            run.ReplaceWith(new XElement(A + "fld", new XAttribute("id", Guid.NewGuid().ToString("B").ToUpperInvariant()), new XAttribute("type", type), run.Elements()));
        return shape;
    }
}
