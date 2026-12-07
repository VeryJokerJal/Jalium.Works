using System.Collections.Immutable;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    private const string PrintDateStyle = "PrintDate";
    private static readonly (string Class, string Name, XName Marker)[] PrintFields =
    [
        ("header", "header", Presentation + "header"),
        ("footer", "footer", Presentation + "footer"),
        ("date-time", "date-time", Presentation + "date-time"),
        ("page-number", "", Text + "page-number")
    ];

    private sealed partial class Reader
    {
        private readonly Dictionary<(string Field, string Name), XElement> _printDeclarations = [];
        private readonly HashSet<XElement> _usedPrintDeclarations = [];

        private (PresentationPrintMaster? Notes, PresentationPageSize? NotesPaper, PresentationPrintMaster? Handout, PresentationPageSize? HandoutPaper)
            ReadPrintMasters(XElement deck, XElement[] pages, Dictionary<string, XElement> masters, string? fallbackMaster,
                Dictionary<string, XElement> paperLayouts)
        {
            foreach (var declaration in deck.Elements())
                if (declaration.Name.Namespace == Presentation &&
                    declaration.Name.LocalName is "header-decl" or "footer-decl" or "date-time-decl" &&
                    Value(declaration, Presentation + "name") is { Length: > 0 } name)
                    _printDeclarations.TryAdd((declaration.Name.LocalName[..^5], name), declaration);

            PresentationPrintMaster? notesMaster = null;
            PresentationPageSize? notesPaper = null;
            XElement[] previousArtwork = [];
            var representatives = pages.Select((page, index) => (Page: page, Index: index, LocalNotes: page.Element(Presentation + "notes")))
                .OrderByDescending(entry => entry.LocalNotes is not null);
            foreach (var (page, index, local) in representatives)
            {
                _token.ThrowIfCancellationRequested();
                string? name = Value(page, Draw + "master-page-name") ?? fallbackMaster;
                var original = name is null ? null : masters.GetValueOrDefault(name)?.Element(Presentation + "notes");
                if (original is null && local is null) continue;
                string location = $"幻灯片 {index + 1} 的备注页";
                var paper = ReadPrintPaper(Value(local, Style + "page-layout-name") ?? Value(original, Style + "page-layout-name"),
                    paperLayouts, location) ?? PresentationDocument.DefaultNotesPaper;
                var primary = local ?? original!;
                var design = ReadPrintFields(original, local, paper, location);
                var thumbnails = primary.Elements(Draw + "page-thumbnail").Take(2).ToArray();
                if (thumbnails.Length > 1)
                    Loss("ODP-PRINT-FRAME", location, "备注页含多张缩略图，打印母版保留首张缩略图位置。");
                var inheritedFrame = original?.Element(Draw + "page-thumbnail");
                var body = ReadNotesBody(original, local, paper, location);
                design = design with
                {
                    SlideFrame = ReadPrintBounds(thumbnails.FirstOrDefault() ?? inheritedFrame, inheritedFrame, paper, location),
                    NotesBody = body
                };
                var artwork = PrintArtworkNodes(original, local);
                if (notesMaster is null)
                {
                    notesMaster = design with { Artwork = ReadPrintArtwork(original, local, location, $"notes-master:{index}") };
                    notesPaper = paper;
                    previousArtwork = artwork;
                }
                else if (notesPaper != paper || notesMaster with { Artwork = [] } != design ||
                    !previousArtwork.SequenceEqual(artwork, XNode.EqualityComparer))
                {
                    Loss("ODP-NOTES-LAYOUT", "备注母版", "各页使用不同的备注纸张、字段或版式。编辑保存时使用首个备注页的母版；讲者备注仍与各自的幻灯片对应。");
                }
            }

            var masterStyles = styles?.Element(Office + "master-styles");
            var handout = masterStyles?.Element(Style + "handout-master");
            if (handout is null)
                return (notesMaster, EffectiveNotesPaper(), null, null);
            const string handoutLocation = "讲义母版";
            var basePaper = notesPaper ?? PresentationDocument.DefaultNotesPaper;
            var handoutPaper = ReadPrintPaper(Value(handout, Style + "page-layout-name"), paperLayouts, handoutLocation) ?? basePaper;
            var frames = ReadHandoutFrames(handout, handoutPaper, handoutLocation);
            var handoutMaster = ReadPrintFields(handout, null, handoutPaper, handoutLocation) with
            {
                HandoutFrames = frames,
                Artwork = ReadPrintArtwork(handout, null, handoutLocation, "handout-master")
            };
            return (notesMaster, EffectiveNotesPaper(), handoutMaster, handoutPaper == basePaper ? null : handoutPaper);

            PresentationPageSize? EffectiveNotesPaper() => notesPaper == PresentationDocument.DefaultNotesPaper ? null : notesPaper;
        }

        private PresentationPageSize? ReadPrintPaper(string? name, Dictionary<string, XElement> layouts, string location)
        {
            if (name is null) return null;
            var properties = layouts.GetValueOrDefault(name)?.Element(Style + "page-layout-properties");
            var paper = new PresentationPageSize(Length(Value(properties, Fo + "page-width")), Length(Value(properties, Fo + "page-height")));
            if (paper.IsValid) return paper.Normalize();
            Loss("ODP-PRINT-PAPER", location, "引用的母版纸张尺寸无效，将使用默认纸张。");
            return null;
        }

        private ImmutableArray<LogicalBounds> ReadHandoutFrames(XElement master, PresentationPageSize paper, string location)
        {
            var shapes = master.Elements(Draw + "page-thumbnail").Take(10).ToArray();
            if (shapes.Length == 0 && Value(master, Presentation + "presentation-page-layout-name") is { } layout)
            {
                var definition = PrintStyle(Style + "presentation-page-layout", layout);
                shapes = definition?.Elements(Presentation + "placeholder")
                    .Where(item => Value(item, Presentation + "object") == "handout").Take(10).ToArray() ?? [];
            }
            if (shapes.Length == 0) return [];
            var frames = shapes.Select(shape => ReadPrintBounds(shape, null, paper, location)).OfType<LogicalBounds>().ToImmutableArray();
            if (frames.Length == shapes.Length && PresentationPrintMaster.ValidHandoutCount(frames.Length) &&
                frames.All(frame => frame.X >= 0 && frame.Y >= 0 && frame.Width >= 12 && frame.Height >= 16 &&
                    frame.X + frame.Width <= paper.Width + .02 && frame.Y + frame.Height <= paper.Height + .02))
                return frames;
            Loss("ODP-HANDOUT-LAYOUT", location, "部分缩略图数量或位置不受支持，将采用可选的标准讲义版式。");
            return [];
        }

        private XElement? PrintStyle(XName kind, string name) =>
            new[] { styles, content }.OfType<XElement>().SelectMany(document => document.Elements())
                .Where(section => section.Name == Office + "styles" || section.Name == Office + "automatic-styles")
                .SelectMany(section => section.Elements(kind)).LastOrDefault(item => Value(item, Style + "name") == name);

        private PresentationPrintMaster ReadPrintFields(XElement? inherited, XElement? page, PresentationPageSize paper, string location)
        {
            var props = _masterStyles.Get("drawing-page", Value(inherited, Draw + "style-name"));
            if (page is not null)
                props = _styles.Get("drawing-page", Value(page, Draw + "style-name"), defaults: false).Over(props);
            return new PresentationPrintMaster
            {
                Background = False(props[Presentation + "background-visible"]) ? "#FFFFFF" : Background(props, location)?.Value,
                Header = Field(0), Footer = Field(1), Date = Field(2), PageNumber = Field(3)
            };

            PresentationMasterText? Field(int index)
            {
                var (kind, declarationKind, marker) = PrintFields[index];
                var original = PrintFieldFrame(inherited, kind);
                var local = PrintFieldFrame(page, kind);
                var frame = local ?? original;
                string? declarationName = declarationKind.Length == 0 ? null :
                    Value(page, Presentation + $"use-{declarationKind}-name") ?? Value(inherited, Presentation + $"use-{declarationKind}-name");
                XElement? declaration = null;
                if (declarationName is not null)
                {
                    if (_printDeclarations.TryGetValue((declarationKind, declarationName), out declaration))
                        _usedPrintDeclarations.Add(declaration);
                    else Loss("ODP-PRINT-FIELD", location, "备注页或讲义引用的页眉、页脚或日期声明缺失。");
                }
                var visibility = props[Presentation + ("display-" + kind)];
                if (frame is null && declaration is null && visibility is null) return null;

                bool auto = declarationKind == "date-time" && Value(declaration, Presentation + "source") == "current-date";
                if (auto && Value(declaration, Style + "data-style-name") is { } dateStyle &&
                    (PrintStyle(NumberStyle + "date-style", dateStyle) is not { } nativeDate ||
                        !nativeDate.Elements().SequenceEqual(PrintDateDefinition().Elements(), XNode.EqualityComparer) ||
                        !True(Value(nativeDate, NumberStyle + "automatic-order"))))
                    Loss("ODP-PRINT-DATE", location, "自动日期会按打印任务的区域设置显示，原日期格式可能简化。");
                var text = declaration?.Value ?? (frame is null || kind == "page-number" || frame.Descendants(marker).Any()
                    ? "" : string.Join('\n', PrintParagraphs(frame).Select(paragraph =>
                        string.Concat(ReadInline(paragraph, Properties.Empty, local is null ? _masterStyles : _styles, location).Select(run => run.Text)))));
                if (text.Length > 8192)
                {
                    Loss("ODP-PRINT-FIELD", location, "打印字段中的长文字被截断。");
                    text = ClipPrintText(text);
                }
                bool visible = visibility is null ? frame is not null || declaration is not null : True(visibility);
                return ReadPrintText(original, local, paper, location, text, visible, auto, index == 3 ? 9 : 11, marker);
            }
        }

        private PresentationMasterText? ReadNotesBody(XElement? inherited, XElement? page, PresentationPageSize paper, string location)
        {
            var original = NotesTextFrames(inherited).FirstOrDefault();
            var local = NotesTextFrames(page).FirstOrDefault();
            return original is null && local is null ? null : ReadPrintText(original, local, paper, location, "", true, false, 12, null);
        }

        private PresentationMasterText ReadPrintText(XElement? inherited, XElement? local, PresentationPageSize paper, string location,
            string text, bool visible, bool auto, double points, XName? marker)
        {
            var properties = inherited is null ? Properties.Empty : FrameTextStyle(inherited, _masterStyles, Properties.Empty);
            if (local is not null) properties = FrameTextStyle(local, _styles, properties);
            var font = ReadRunStyle(properties, local is null ? _masterStyles : _styles, location);
            if (font.Underline == true)
                Loss("ODP-PRINT-TEXT", location, "打印字段或备注母版中的下划线会简化。");
            return new(text, visible)
            {
                Bounds = ReadPrintBounds(local ?? inherited, inherited, paper, location),
                PointSize = font.PointSize ?? points, FontFamily = font.LatinFont, EastAsianFont = font.EastAsianFont,
                Color = font.Color, Bold = font.Bold == true, Italic = font.Italic == true, AutomaticDate = auto,
                Alignment = Alignment(properties[Fo + "text-align"] ?? properties[Draw + "textarea-horizontal-align"]) ?? ParagraphAlignment.Left
            };

            Properties FrameTextStyle(XElement shape, StyleCatalog catalog, Properties basis)
            {
                var frame = catalog.Get("presentation", Value(shape, Presentation + "style-name"), defaults: false)
                    .Over(catalog.Get("graphic", Value(shape, Draw + "style-name"), defaults: false).Over(basis));
                var field = marker is null ? null : shape.Descendants(marker).FirstOrDefault();
                var paragraph = field?.Ancestors().FirstOrDefault(node => node.Name == Text + "p" || node.Name == Text + "h") ??
                    PrintParagraphs(shape).FirstOrDefault();
                var style = catalog.Get("paragraph", Value(paragraph, Text + "style-name"), defaults: false)
                    .Over(catalog.Get("paragraph", Value(shape, Draw + "text-style-name"), defaults: false).Over(frame));
                if (field is null) field = paragraph?.Elements(Text + "span").FirstOrDefault();
                if (field is not null)
                    foreach (var span in field.AncestorsAndSelf(Text + "span").Reverse())
                        style = catalog.Get("text", Value(span, Text + "style-name"), defaults: false).Over(style);
                return style;
            }
        }

        private LogicalBounds? ReadPrintBounds(XElement? shape, XElement? inherited, PresentationPageSize paper, string location)
        {
            if (shape is null) return null;
            string? transform = Value(shape, Draw + "transform");
            var bounds = new LogicalBounds(Measure("x", paper.Width, 0), Measure("y", paper.Height, 0),
                Measure("width", paper.Width, double.NaN), Measure("height", paper.Height, double.NaN));
            if (double.IsNaN(bounds.Width) && double.IsNaN(bounds.Height) && transform is null) return null;
            if (transform is not null)
                Loss("ODP-PRINT-FRAME", location, "打印框的旋转或几何变换会简化。");
            if (PresentationPrintMaster.ValidBounds(bounds)) return bounds;
            Loss("ODP-PRINT-FRAME", location, "无效的打印框尺寸将使用默认位置。");
            return null;

            double Measure(string part, double axis, double fallback)
            {
                var value = Value(shape, Svg + part) ?? (transform is null ? Value(inherited, Svg + part) : null);
                return Ratio(value) is { } ratio ? axis * ratio : Length(value, fallback);
            }
        }

        private ImmutableArray<SlideObject> ReadPrintArtwork(XElement? inherited, XElement? local, string location, string key)
        {
            var items = ReadArt(inherited, _masterStyles, key)
                .AddRange(ReadArt(local, _styles, key + ":page"));
            if (items.Length <= 512) return items;
            Loss("ODP-PRINT-ARTWORK", location, "母版装饰超出支持数量，超出的图形仅随源文件保留。");
            return items[..512];

            ImmutableArray<SlideObject> ReadArt(XElement? container, StyleCatalog catalog, string id)
            {
                if (container is null) return [];
                var wanted = Artwork(container).ToHashSet();
                return MasterArtwork(ReadObjects(container, catalog, location, id,
                    skipShape: shape => ReferenceEquals(shape.Parent, container) && !wanted.Contains(shape)), location);
            }
        }

        private ImmutableArray<SlideObject> MasterArtwork(ImmutableArray<SlideObject> objects, string location, bool keepGroups = false)
        {
            bool limited = !keepGroups && objects.Any(item => item.Group is not null || item.ClickAction is not null);
            int visited = 0;
            var artwork = ReadLayer(keepGroups ? objects : SlideObjectTree.Project(objects));
            if (limited) Loss("ODP-MASTER-ARTWORK", location, "超出支持范围的母版图形、复杂文字、嵌入对象或动作会在另存时简化。");
            return artwork;

            ImmutableArray<SlideObject> ReadLayer(IEnumerable<SlideObject> items)
            {
                var result = ImmutableArray.CreateBuilder<SlideObject>();
                foreach (var item in items)
                {
                    if (++visited > SlideDesignProjection.MaximumArtworkObjects) { limited = true; break; }
                    if (item.Group is { } group)
                    {
                        var children = ReadLayer(group.Children);
                        if (!children.IsEmpty) result.Add(item with { Group = group with { Children = children }, ClickAction = null });
                        limited |= children.IsEmpty || item.ClickAction is not null;
                        continue;
                    }
                    if (item.Kind is not (SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse or SlideObjectKind.Line or SlideObjectKind.Image))
                    {
                        limited = true;
                        continue;
                    }
                    limited |= item.ClickAction is not null || item.Text.Length > 8192 || item.RichText?.Paragraphs.Any(paragraph =>
                        paragraph.Bullet != SlideBulletKind.None || paragraph.Runs.Length > 1 ||
                        paragraph.Runs.Any(run => run.Style is { Italic: true } or { Underline: true })) == true;
                    result.Add(item with { ClickAction = null, RichText = null, Text = ClipPrintText(item.Text) });
                }
                return result.ToImmutable();
            }
        }

        private static XElement[] PrintArtworkNodes(XElement? inherited, XElement? local) =>
            Artwork(inherited).Concat(Artwork(local)).ToArray();

        private static IEnumerable<XElement> Artwork(XElement? source)
        {
            if (source is null) return [];
            var fields = PrintFields.Select(field => PrintFieldFrame(source, field.Class)).OfType<XElement>();
            var excluded = NotesTextFrames(source).Concat(fields).ToHashSet();
            return source.Elements().Where(shape => shape.Name.Namespace == Draw && shape.Name != Draw + "page-thumbnail" &&
                !excluded.Contains(shape) && !True(Value(shape, Presentation + "placeholder")));
        }

        private static XElement? PrintFieldFrame(XElement? root, string kind) =>
            root?.Elements(Draw + "frame").FirstOrDefault(frame =>
                Value(frame, Presentation + "class") == kind || kind == "page-number" &&
                Value(frame, Presentation + "class") is null && frame.Descendants(Text + "page-number").Any());

        private static XElement[] NotesTextFrames(XElement? root)
        {
            if (root?.Name != Presentation + "notes") return [];
            var frames = root.Elements(Draw + "frame").Where(frame => frame.Element(Draw + "text-box") is not null).ToArray();
            var body = frames.Where(frame => Value(frame, Presentation + "class") == "notes").ToArray();
            return body.Length != 0 || frames.Length != 1 || Value(frames[0], Presentation + "class") is not null ||
                frames[0].Descendants(Text + "page-number").Any() ? body : frames;
        }

        private static IEnumerable<XElement> PrintParagraphs(XElement frame) =>
            frame.Element(Draw + "text-box")?.Descendants().Where(node => node.Name == Text + "p" || node.Name == Text + "h") ?? [];

        private static string ClipPrintText(string text) => text.Length <= 8192 ? text : text[..(char.IsHighSurrogate(text[8191]) ? 8191 : 8192)];
    }
}
