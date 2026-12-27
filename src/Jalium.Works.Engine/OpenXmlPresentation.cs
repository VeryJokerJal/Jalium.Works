using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const double EmuPerPoint = PresentationPageSize.EmuPerPoint;
    private const string DeckMime = "application/vnd.openxmlformats-officedocument.presentationml.";
    private const string ThemeMime = "application/vnd.openxmlformats-officedocument.theme+xml";

    private static PresentationDocument ReadPresentation(PackageReader package, string part, XElement main,
        ImmutableArray<CompatibilityNotice>.Builder notices, out PresentationPackageLayout? sourceLayout)
    {
        package.TrackIdentities(PresentationSlideOrderEdit.IsSlideIdentity);
        var sourceSlides = ImmutableDictionary.CreateBuilder<Guid, PresentationSourceSlide>();
        var orderInspector = new PresentationSlideOrderInspector(package, part);
        orderInspector.Inspect(part, main);
        var view = ReadPresentationView(package, part, notices);
        var slideSize = Child(main, "sldSz");
        var width = Number(Attr(slideSize, "cx"), 960 * EmuPerPoint) / EmuPerPoint;
        var height = Number(Attr(slideSize, "cy"), 540 * EmuPerPoint) / EmuPerPoint;
        var images = new PresentationImageReader(package, notices);
        var visualReader = new SlideVisualReader(package, notices);
        var designs = new PresentationDesignReader(package, part, main, images, visualReader);
        string? notesMasterPart = package.Related(part, "notesMaster");
        string? handoutMasterPart = package.Related(part, "handoutMaster");
        var notesMaster = designs.PrintMaster(notesMasterPart, notes: true);
        var handoutMaster = designs.PrintMaster(handoutMasterPart, notes: false);
        orderInspector.Inspect(notesMasterPart, designs.Part(notesMasterPart));
        orderInspector.Inspect(handoutMasterPart, designs.Part(handoutMasterPart));
        var slides = ImmutableArray.CreateBuilder<Slide>();
        var tableStyles = package.Related(part, "tableStyles") is { } stylePart ? package.TryXml(stylePart) : null;
        var tableDefaults = Child(Child(Child(main, "defaultTextStyle"), "lvl1pPr"), "defRPr");
        long tableCells = 0;
        long chartCells = 0;
        int equations = 0;
        var slideParts = new List<(string Part, Guid Id)>();
        var slideIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var nativeSlideIds = new Dictionary<uint, Guid>();
        var usedMasters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool completeMasterMapping = true;
        string? defaultLayoutPart = null;
        bool hasBlankLayout = false;
        foreach (var item in Items(Child(main, "sldIdLst"), "sldId"))
        {
            package.CheckCancellation();
            var relationship = RelationshipId(item);
            var slidePart = relationship is null ? null : package.Related(part, "slide", relationship);
            if (slidePart is null)
                throw new InvalidDataException("演示文件含有缺失的幻灯片关系。");
            Guid id = package.Identity($"slide:{slideParts.Count}");
            if (!slideIds.TryAdd(slidePart, id)) throw new InvalidDataException("演示文件含有重复的幻灯片关系。");
            if (TryPresentationSlideId(item, out uint nativeId)) nativeSlideIds.TryAdd(nativeId, id);
            slideParts.Add((slidePart, id));
        }
        int noticesBeforeShows = notices.Count;
        var shows = ReadCustomShows(package, part, main, slideIds, notices, out var customShowIds);
        bool opaqueShows = notices.Count != noticesBeforeShows;
        var defaultShow = ReadPresentationShowSettings(package, part, customShowIds, notices);
        var notesBySlide = slideParts.ToDictionary(entry => entry.Part, entry => package.Related(entry.Part, "notesSlide"),
            StringComparer.OrdinalIgnoreCase);
        var sharedNotes = notesBySlide.Values.OfType<string>().GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Guid[] slideOrder = slideParts.Select(entry => entry.Id).ToArray();
        var sections = ReadPresentationSections(package, part, main, nativeSlideIds, slideOrder, notices);
        var sectionIds = sections.Select(section => section.Id).ToHashSet();
        var comments = new PresentationCommentReader(package, part, notices);
        var slideNumbers = nativeSlideIds.ToDictionary(item => item.Value, item => item.Key);
        var mediaReader = new PresentationMediaReader(package, notices);
        HashSet<string>? uniqueChartParts = null;
        foreach (var (slidePart, slideId) in slideParts)
        {
            package.CheckCancellation();
            int noticesBeforeSlide = notices.Count;
            var actionReader = new SlideActionReader(package, slidePart, slideIds, slideOrder, customShowIds, notices);
            var slide = package.Xml(slidePart);
            orderInspector.Inspect(slidePart, slide, slideId);
            var mediaTiming = ReadSlideMediaTiming(slide);
            var content = Child(slide, "cSld");
            var tree = Child(content, "spTree");
            var layoutPath = package.Related(slidePart, "slideLayout");
            var layout = designs.Part(layoutPath);
            var masterPath = layoutPath is null ? null : package.Related(layoutPath, "slideMaster");
            var master = designs.Part(masterPath);
            orderInspector.Inspect(layoutPath, layout);
            orderInspector.Inspect(masterPath, master);
            if (master is null || masterPath is null || master.Name.LocalName != "sldMaster" || layout?.Name.LocalName != "sldLayout" ||
                package.RelationshipTypes(slidePart).Count(type => type == "slideLayout") != 1 ||
                package.RelationshipTypes(layoutPath!).Count(type => type == "slideMaster") != 1) completeMasterMapping = false;
            else
            {
                usedMasters.Add(masterPath);
                bool isBlank = Attr(layout, "type") == "blank";
                if (main.Name == P + "presentation" && layout?.Name == P + "sldLayout" &&
                    (defaultLayoutPart is null || isBlank && !hasBlankLayout))
                {
                    defaultLayoutPart = layoutPath;
                    hasBlankLayout = isBlank;
                }
            }
            var themePath = masterPath is null ? null : package.Related(masterPath, "theme");
            var theme = designs.Part(themePath);
            var designBinding = designs.Bind(layoutPath, slide);
            var scheme = ChildrenDeep(theme, "clrScheme").FirstOrDefault();
            var colorMap = Child(Child(slide, "clrMapOvr"), "overrideClrMapping")
                ?? Child(Child(layout, "clrMapOvr"), "overrideClrMapping") ?? Child(master, "clrMap");
            var fontScheme = ChildrenDeep(theme, "fontScheme").FirstOrDefault();
            var readBullet = images.BulletReader(slidePart);
            var tableReader = new PresentationTableReader(tableStyles, scheme, fontScheme, tableDefaults, colorMap, notices, slidePart, readBullet);
            var layoutTree = Child(Child(layout, "cSld"), "spTree");
            var masterTree = Child(Child(master, "cSld"), "spTree");

            string? background = Solid(Child(Child(content, "bg"), "bgPr"), scheme)
                ?? Solid(Child(Child(Child(layout, "cSld"), "bg"), "bgPr"), scheme)
                ?? Solid(Child(Child(Child(master, "cSld"), "bg"), "bgPr"), scheme);
            bool limited = false;
            var nativeShapeIds = new Dictionary<uint, Guid>();
            var ambiguousShapeIds = new HashSet<uint>();
            var nativeConnectors = new Dictionary<Guid, XElement>();
            var nativeConnectionSites = new HashSet<Guid>();
            var uniqueNativeElements = UniquePresentationShapes(tree);
            var sourceShapes = ImmutableDictionary.CreateBuilder<Guid, PresentationSourceShape>();
            HashSet<string>? uniqueChartRelationships = null;
            int sourceIndex = 0, diagramMembers = 0;
            HashSet<string>? uniqueDiagramRelationships = null;
            var shapes = ResolvePresentationConnectors(ReadObjects(tree, 0), nativeConnectors, nativeShapeIds, nativeConnectionSites,
                sourceShapes, slidePart, notices);
            if (limited || Items(Child(slide, "extLst"), "ext").Any(extension =>
                    Attr(extension, "uri") is not (ReadingOrderExtensionUri or RehearsalExtensionUri or ModernCommentsExtension)))
                notices.Add(Loss("PPT-OBJECTS", slidePart, "部分高级对象、组合属性或扩展仅随原件保留。"));

            string notes = "";
            string? notesPart = notesBySlide[slidePart];
            PresentationTextSource? notesSource = null;
            bool nativeNotesReadable = notesPart is null;
            if (notesPart is not null && package.TryXml(notesPart) is { } notesContent)
            {
                nativeNotesReadable = notesContent.Name == P + "notes";
                orderInspector.Inspect(notesPart, notesContent, slideId);
                var bodies = PresentationNotesBodies(notesContent).ToArray();
                notes = string.Join('\n', bodies.SelectMany(body => Items(body, "p"))
                    .Select(PrintParagraph));
                if (bodies is [var body] && !sharedNotes.Contains(notesPart) &&
                    package.RelationshipTypes(slidePart).Count(type => type == "notesSlide") == 1)
                    notesSource = InspectPresentationText(body, PresentationTextEdit.Paragraphs(notes));
            }
            var transition = ReadSlideTransition(slide, slidePart, notices);
            var mediaObjects = SlideObjectTree.All(shapes).Where(shape => shape.Media is not null).Select(shape => shape.Id).ToHashSet();
            var mediaIds = nativeShapeIds.Where(entry => mediaObjects.Contains(entry.Value))
                .Select(entry => entry.Key).ToHashSet();
            var animations = ReadSlideAnimations(slide, slidePart, slides.Count, slideId, nativeShapeIds, shapes, mediaIds, package, notices);
            slides.Add(new Slide(slideId, background ?? "#FFFFFF", shapes, notes, Attr(slide, "show") is "0" or "false")
            {
                Design = designBinding,
                Transition = transition,
                Animations = animations,
                Rehearsal = ReadSlideRehearsal(slide, transition, animations, nativeShapeIds, slidePart, notices),
                ReadingOrder = ReadSlideReadingOrder(slide, nativeShapeIds, slidePart, notices)
            });
            int noticesBeforeComments = notices.Count;
            comments.Read(slidePart, slide, slideId, slideNumbers.GetValueOrDefault(slideId), shapes, nativeShapeIds, uniqueNativeElements);
            string? classicComments = package.Related(slidePart, "comments");
            string? copyDependency = notices.Skip(noticesBeforeSlide)
                .FirstOrDefault(notice => notice.Impact == CompatibilityImpact.PotentialLoss)?.Location;
            if (!nativeNotesReadable && copyDependency is null) copyDependency = notesPart;
            if (copyDependency is null && package.RelationshipTypes(slidePart).Any(type =>
                type is not ("slideLayout" or "notesSlide" or "image" or "audio" or "video" or "media" or "hyperlink" or "slide" or "chart" or "comments")))
                copyDependency = slidePart;
            sourceSlides.TryAdd(slideId, new(slidePart, notesPart, notesSource, sourceShapes.ToImmutable())
            {
                LayoutPart = layout?.Name == P + "sldLayout" && master?.Name == P + "sldMaster" ? layoutPath : null,
                CopyDependency = copyDependency,
                NativeNotesReadable = nativeNotesReadable,
                CopyableComments = !notices.Skip(noticesBeforeComments).Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss) &&
                    (classicComments is null || package.RelationshipTypes(classicComments).Count == 0),
                ShapeAppendIndex = slide.Name == P + "sld" && tree?.Name == P + "spTree" &&
                    tree.Element(P + "nvGrpSpPr") is not null && tree.Element(P + "grpSpPr") is not null ? sourceIndex : null
            });

            ImmutableArray<SlideObject> ReadObjects(XElement? container, int depth)
            {
                var items = ImmutableArray.CreateBuilder<SlideObject>();
                foreach (var element in container?.Elements() ?? [])
                {
                    var zoom = NativeZoom(element);
                    var nativeZoomItem = zoom?.Elements().FirstOrDefault();
                    var fallbackZoom = zoom is null ? null : ZoomFallback(element, zoom);
                    var shape = fallbackZoom ?? NativeMathShape(element) ?? NativeModelShape(element) ?? element;
                    SlideZoom? zoomSettings = null;
                    if (zoom is not null && zoom.Name.Namespace != SummaryZoomNamespace && fallbackZoom is not null)
                    {
                        zoomSettings = ReadZoomItem(zoom.Element(zoom.Name.Namespace + (zoom.Name.LocalName + "Obj")), nativeSlideIds, sectionIds);
                        if (zoomSettings is not null && nativeZoomItem is not null)
                            shape = NativeZoomPicture(fallbackZoom, nativeZoomItem);
                        else
                            notices.Add(Loss("PPT-ZOOM-TARGET", slidePart, "无法识别缩放目标或设置，已保留可读取的缩略图。"));
                    }
                    if (shape.Name.LocalName is "nvGrpSpPr" or "grpSpPr") continue;
                    if (shape.Name.LocalName != "grpSp" && shape.Name.LocalName is not ("sp" or "cxnSp" or "pic") &&
                        SlideTableElement(shape) is null && SlideChartElement(shape) is null && ModelElement(shape) is null &&
                        DiagramElement(shape) is null)
                    {
                        limited = true;
                        continue;
                    }

                    package.CheckCancellation();
                    int index = sourceIndex++;
                    if (sourceIndex + diagramMembers > SlideObjectTree.MaximumObjects)
                        throw new InvalidDataException("幻灯片对象数量超出支持范围。");
                    string shapeIdentity = $"slide:{slides.Count}:shape:{index}";
                    if (shape.Name.LocalName == "grpSp")
                    {
                        if (depth == SlideObjectTree.MaximumDepth)
                        {
                            limited = true;
                            continue;
                        }
                        var children = ReadObjects(shape, depth + 1);
                        if (children.IsEmpty) { limited = true; continue; }
                        var groupProperties = Child(shape, "grpSpPr");
                        var groupTransform = Child(groupProperties, "xfrm");
                        if (groupProperties?.Elements().Any(item => item.Name.LocalName != "xfrm") == true ||
                            Items(Child(shape, "extLst"), "ext").Any(ext => Attr(ext, "uri") != DiagramExtension.NamespaceName))
                            limited = true;
                        bool summary = false;
                        if (zoom?.Name == SummaryZoomNamespace + "summaryZm")
                        {
                            var settings = zoom.Elements(SummaryZoomNamespace + "summaryZmObj")
                                .Take(children.Length + 1).Select(entry => ReadZoomItem(entry, nativeSlideIds, sectionIds)).ToArray();
                            summary = settings.Length == children.Length && settings.All(setting => setting is not null) &&
                                children.All(PresentationZooms.IsPreview);
                            if (summary)
                                children = [.. children.Select((child, slot) =>
                                    child with { ClickAction = ZoomAction(settings[slot]!, child.ClickAction?.ScreenTip) })];
                            else
                                notices.Add(Loss("PPT-ZOOM-SUMMARY", slidePart, "摘要缩放的目标或缩略图不完整，已保留可读取的对象。"));
                        }
                        var grouped = ReadGroup(shape, groupTransform, children, package.Identity(shapeIdentity), index);
                        grouped = ReadDiagramExtension(shape, grouped, slidePart, notices);
                        AppendShape(items, shape, grouped with
                            { ClickAction = zoom is null ? actionReader.Read(shape) : null, IsZoomSummary = summary }, groupTransform);
                        continue;
                    }

                    var properties = Child(shape, "spPr");
                    var text = Child(shape, "txBody");
                    var placeholder = depth == 0 ? SlideShapePlaceholder(shape) : null;
                    var fallback = placeholder is not null ? MatchPlaceholder(layoutTree, placeholder) ?? MatchPlaceholder(masterTree, placeholder) : null;
                    var localTransform = Child(shape, "xfrm") ?? Child(properties, "xfrm");
                    var transform = localTransform ?? Child(Child(fallback, "spPr"), "xfrm");
                    var location = Child(transform, "off");
                    var size = Child(transform, "ext");
                    var connector = ReadPresentationConnector(shape, slidePart, notices, out bool connectorEditable);
                    double minimum = connector is null ? 1 : 0;
                    var bounds = new LogicalBounds(Number(Attr(location, "x"), 40 * EmuPerPoint) / EmuPerPoint,
                        Number(Attr(location, "y"), (25 + index * 60) * EmuPerPoint) / EmuPerPoint,
                        Math.Clamp(Number(Attr(size, "cx"), Math.Max(1, width - 80) * EmuPerPoint) / EmuPerPoint, minimum, 14_400),
                        Math.Clamp(Number(Attr(size, "cy"), 55 * EmuPerPoint) / EmuPerPoint, minimum, 14_400));
                    if (DiagramElement(shape) is { } diagramLink)
                    {
                        uniqueDiagramRelationships ??= (tree?.Descendants(DiagramMl + "relIds") ?? [])
                            .Select(link => (string?)link.Attribute(R + "dm")).OfType<string>()
                            .GroupBy(key => key, StringComparer.Ordinal).Where(g => g.Count() == 1)
                            .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
                        bool unique = (string?)diagramLink.Attribute(R + "dm") is { } key && uniqueDiagramRelationships.Contains(key);
                        var diagram = ReadSlideDiagram(package, slidePart, diagramLink, shapeIdentity, package.Identity(shapeIdentity),
                            bounds, slideId, notices, unique, out var diagramSource);
                        if (diagram.Group is { } generated)
                        {
                            diagramMembers += generated.Children.Length;
                            if (sourceIndex + diagramMembers > SlideObjectTree.MaximumObjects || depth == SlideObjectTree.MaximumDepth)
                                throw new InvalidDataException("图示节点超出幻灯片对象或嵌套上限。");
                        }
                        AppendShape(items, shape, diagram with
                        {
                            Rotation = Number(Attr(transform, "rot")) / 60_000, ClickAction = actionReader.Read(shape)
                        }, transform, diagramSource: diagramSource);
                        continue;
                    }
                    if (SlideChartElement(shape) is { } chartElement)
                    {
                        try
                        {
                            OfficeChartPackageSource? chartSource = null;
                            var chart = ReadSlideChart(package, slidePart, chartElement, shapeIdentity,
                                new(slideId, package.Identity(shapeIdentity)), notices, editable => chartSource = editable);
                            if (chart is null)
                                throw new InvalidDataException("当前图表类型、数据或关系超出可编辑范围。");
                            chartCells += (long)chart.Categories.Length * (chart.Series.Length + 1);
                            if (chartCells > SlideChart.MaximumDocumentCells)
                                throw new InvalidDataException("演示文稿超出图表数据预算。");
                            AppendShape(items, shape, new SlideObject(package.Identity(shapeIdentity), SlideObjectKind.Chart, bounds,
                                Rotation: Number(Attr(transform, "rot")) / 60_000)
                                { Chart = chart, ClickAction = actionReader.Read(shape) }, transform,
                                chartSource: chartSource is not null && HasUniqueChartReference(chartElement, chartSource.Part) ? chartSource : null);
                        }
                        catch (InvalidDataException error)
                        {
                            notices.Add(Loss("PPT-CHART-UNMODELED", slidePart, error.Message));
                        }
                        continue;
                    }
                    if (SlideTableElement(shape) is { } tableElement)
                    {
                        try
                        {
                            var (table, limitedStyle) = tableReader.Read(tableElement, SlideTable.MaximumDocumentCells - tableCells);
                            tableCells += (long)table.RowCount * table.ColumnCount;
                            if (limitedStyle || Attr(transform, "flipH") is "1" or "true" || Attr(transform, "flipV") is "1" or "true")
                                notices.Add(Loss("PPT-TABLE-STYLE", slidePart, "部分表格主题效果、动态域或高级绘图属性仅随原件保留。"));
                            AppendShape(items, shape, new SlideObject(package.Identity(shapeIdentity), SlideObjectKind.Table,
                                bounds with { Width = table.Width, Height = table.Height },
                                Rotation: Number(Attr(transform, "rot")) / 60_000)
                                { Table = table, ClickAction = actionReader.Read(shape) }, transform);
                        }
                        catch (InvalidDataException error)
                        {
                            notices.Add(Loss("PPT-TABLE-GRID", slidePart, error.Message));
                        }
                        continue;
                    }
                    if (ModelElement(shape) is { } model)
                    {
                        var (visual, posterPart) = visualReader.Model(shape, model, slidePart, new(slideId, package.Identity(shapeIdentity)));
                        var poster = images.Read(posterPart, slidePart, required: true);
                        if (visual is not null && poster?.Id == VisualPlaceholder.Id) poster = null;
                        if (poster is not null || visual is not null)
                            AppendShape(items, shape, new SlideObject(package.Identity(shapeIdentity), SlideObjectKind.Image, bounds,
                                Rotation: Number(Attr(transform, "rot")) / 60_000, AssetId: poster?.Id)
                                { Visual = visual, ClickAction = actionReader.Read(shape) }, transform);
                        continue;
                    }
                    if (shape.Name.LocalName == "pic")
                    {
                        var media = mediaReader.Read(shape, slidePart, mediaTiming);
                        var pictureFill = Child(shape, "blipFill");
                        var blip = Child(pictureFill, "blip");
                        var imageId = EmbedId(blip);
                        var imagePart = imageId is null ? null : package.Related(slidePart, "image", imageId);
                        var visual = media is null ? visualReader.Svg(blip, slidePart, new(slideId, package.Identity(shapeIdentity))) : null;
                        var asset = imagePart?.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) == true && visual is not null
                            ? null : images.Read(imagePart, slidePart, media is null && visual is null || imageId is not null);
                        if (visual is not null && asset?.Id == VisualPlaceholder.Id) asset = null;
                        if (asset is null && media is null && visual is null) continue;
                        var crop = PictureCrop(pictureFill);
                        var mask = ReadPictureMask(properties, out var maskAdjustments, out var pictureOutline, out bool limitedMask);
                        var opacity = ReadPictureOpacity(blip, out bool limitedEffects);
                        var original = images.ReadOriginal(blip, slidePart, media is null && visual is null ? asset : null);
                        if (crop is { IsValid: false } || limitedEffects || limitedMask ||
                            (media is not null && (mask != SlidePictureMask.Rectangle || pictureOutline is not null || opacity is not null)) ||
                            Child(pictureFill, "tile") is not null)
                            notices.Add(Loss("PPT-IMAGE-STYLE", imagePart ?? slidePart, "图片的高级效果、平铺或特殊裁剪需要在原件中保留。"));
                        bool nativePlayback = Attr(Child(SlideNonVisualProperties(shape), "hlinkClick"), "action") == "ppaction://media";
                        AppendShape(items, shape, new SlideObject(package.Identity(shapeIdentity),
                            media is null ? SlideObjectKind.Image : SlideObjectKind.Media, bounds,
                            Rotation: Number(Attr(transform, "rot")) / 60_000, AssetId: asset?.Id,
                            Crop: (asset is not null || visual is not null) && crop is { IsValid: true } ? crop : null)
                            { Media = media, Visual = visual, PictureMask = media is null ? mask : SlidePictureMask.Rectangle,
                                PictureMaskAdjustments = media is null ? maskAdjustments : default,
                                PictureOutline = media is null ? pictureOutline : null,
                                PictureOpacity = media is null ? opacity : null,
                                OriginalPictureAssetId = original,
                                ClickAction = media is not null && nativePlayback ? null :
                                    zoomSettings is not null && media is null && (asset is not null || visual?.Kind == SlideVisualKind.Svg)
                                        ? ZoomAction(zoomSettings, actionReader.Read(shape)?.ScreenTip) : actionReader.Read(shape),
                                Design = media is null && designBinding is not null ? PresentationDesignReader.BindPicture(placeholder, localTransform) : null }, transform);
                        continue;
                    }
                    string? geometry = Attr(Child(properties, "prstGeom"), "prst");
                    var kind = geometry switch
                    {
                        _ when shape.Name.LocalName == "cxnSp" => SlideObjectKind.Line,
                        "ellipse" => SlideObjectKind.Ellipse,
                        "line" => SlideObjectKind.Line,
                        _ when Attr(Child(Child(shape, "nvSpPr"), "cNvSpPr"), "txBox") is "1" or "true" || placeholder is not null => SlideObjectKind.Text,
                        _ => SlideObjectKind.Rectangle
                    };
                    if (properties?.Elements().Any(el => el.Name.LocalName is "custGeom" or "gradFill" or "blipFill" or "pattFill") == true ||
                        shape.Name.LocalName != "cxnSp" && geometry is not (null or "rect" or "ellipse" or "line"))
                        notices.Add(Loss("PPT-SHAPE", slidePart, "自定义路径、渐变或特殊图形按基础几何显示。"));
                    var defaults = SlideTextDefaultParagraph(text) ?? Child(Child(text, "lstStyle"), "lvl1pPr");
                    var paragraph = defaults ?? ChildrenDeep(text, "pPr").FirstOrDefault();
                    bool richText = text is not null && HasRichSlideText(text);
                    var font = Child(defaults, "defRPr") ?? (designBinding is not null && richText ? Child(paragraph, "defRPr") :
                        ChildrenDeep(text, "rPr").FirstOrDefault() ?? ChildrenDeep(text, "defRPr").FirstOrDefault());
                    var align = ReadSlideTextAlignment(Attr(paragraph, "algn")) ?? ParagraphAlignment.Left;
                    var contentText = string.Join('\n', Items(text, "p").Select(para => string.Concat(para.Elements().Select(run =>
                        run.Name.LocalName == "br" ? "\n" : Child(run, "t")?.Value ?? ""))));
                    var defaultTextSize = Attr(placeholder, "type") is "title" or "ctrTitle" ? 36 : 22;
                    var color = Solid(font, scheme) ?? "#172A24";
                    var fill = Solid(properties, scheme);
                    var outline = Solid(Child(properties, "ln"), scheme);
                    var objectDesign = designBinding is null ? null : designs.BindShape(shape, placeholder, localTransform, paragraph, font, readBullet);
                    bool trackParagraphLayout = objectDesign?.TextBody is not null;
                    var textBox = ReadSlideTextBox(text, trackParagraphLayout ? null : Child(fallback, "txBody"), font, fontScheme, kind,
                        placeholder, out bool limitedTextBox);
                    if (trackParagraphLayout && textBox is not null)
                        textBox = textBox with { LineSpacingPoints = null, LineSpacingRatio = null };
                    var item = new SlideObject(package.Identity(shapeIdentity), kind, bounds, contentText,
                        Math.Clamp(Number(Attr(font, "sz"), defaultTextSize * 100) / 100, 1, 400), color, fill,
                        Attr(font, "b") is "1" or "true", outline, Number(Attr(transform, "rot")) / 60_000, align)
                        { TextBox = textBox, ClickAction = actionReader.Read(shape), Design = objectDesign, Connector = connector };
                    if (text is not null && kind is SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse &&
                        (richText || textBox is { Columns: > 1 } || trackParagraphLayout))
                    {
                        try
                        {
                            var rich = ReadSlideRichText(text, properties => Solid(properties, scheme), slidePart, notices, ref equations,
                                out bool limitedRich, designBinding is not null ? properties => designs.Paint(properties) : null,
                                trackParagraphLayout: trackParagraphLayout, readPicture: readBullet);
                            limitedTextBox |= limitedRich;
                            item = item.WithRichText(rich);
                        }
                        catch (InvalidDataException)
                        { limitedTextBox = true; }
                    }
                    if (limitedTextBox)
                        notices.Add(Loss("PPT-TEXT-BOX", slidePart, "部分复杂项目符号、字段、纵排、特殊文字效果或段落属性仅随原件保留。"));
                    AppendShape(items, shape, item, transform, connectorEditable);
                }
                return items.ToImmutable();
            }

            bool HasUniqueChartReference(XElement chart, string chartPart)
            {
                uniqueChartParts ??= package.UniqueRelatedParts("chart");
                uniqueChartRelationships ??= (tree?.Descendants(ChartXml + "chart") ?? []).Select(RelationshipId).OfType<string>()
                    .GroupBy(id => id, StringComparer.Ordinal).Where(group => group.Count() == 1)
                    .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
                return RelationshipId(chart) is { } id && uniqueChartParts.Contains(chartPart) && uniqueChartRelationships.Contains(id);
            }

            void AppendShape(ImmutableArray<SlideObject>.Builder owner, XElement native, SlideObject shape, XElement? transform,
                bool connectorEditable = false, OfficeChartPackageSource? chartSource = null, PresentationDiagramSource? diagramSource = null)
            {
                var properties = SlideNonVisualProperties(native);
                var model = ReadShapeAccessibility(properties, shape with
                {
                    Effects = SlideShapeEffects.HasContainer(shape) ? SlideShapeEffects.Read(
                        Child(native, shape.Group is null ? "spPr" : "grpSpPr")) : null,
                    FlipHorizontal = Attr(transform, "flipH") is "1" or "true",
                    FlipVertical = Attr(transform, "flipV") is "1" or "true"
                });
                if (model.Effects is { Present: not SlideEffectKind.None } effects)
                {
                    var support = effects.Capabilities(model);
                    string location = slidePart + "#" + (Attr(properties, "id") ?? model.Id.ToString("N"));
                    CompatibilityNotice notice = support.RequiresSourcePackage
                        ? Loss("PPT-EFFECT-SOURCE", location, "效果含有关联资源或扩展标记，请使用原始包保存。")
                        : support.PreservedOnly != SlideEffectKind.None
                            ? new("PPT-EFFECT-PRESERVED", location, CompatibilityImpact.Limited,
                                $"已保留{SlideShapeEffects.Describe(support.PreservedOnly)}的原始参数。" +
                                (support.ApprovedAppearance == SlideEffectKind.None ? "仅显示基础图形或可预览的部分。" :
                                    $"Works 使用已选的{SlideShapeEffects.Describe(support.ApprovedAppearance)}替代预览。"))
                            : new("PPT-EFFECT-PREVIEW", location, CompatibilityImpact.Information,
                                "形状效果按填充轮廓静态近似显示。原始参数可保存在 PPTX 中。");
                    notices.Add(notice with { Targets = [new(slideId, model.Id)] });
                }
                owner.Add(model);
                if (model.Connector is not null) nativeConnectors.TryAdd(model.Id, native);
                bool connectionSites = HasNativeConnectionSites(native, model.Kind);
                if (connectionSites) nativeConnectionSites.Add(model.Id);
                if (NativePresentationShapeId(native) is { } sourceId &&
                    ReferenceEquals(uniqueNativeElements.GetValueOrDefault(sourceId), native))
                    sourceShapes.TryAdd(model.Id, InspectSourceShape(native, sourceId, model) with
                    {
                        ConnectorEditable = connectorEditable,
                        NativeConnectionSites = connectionSites,
                        ChartSource = chartSource,
                        NativeDiagram = DiagramElement(native) is not null,
                        DiagramSource = diagramSource
                    });
                if (uint.TryParse(Attr(properties, "id"), System.Globalization.NumberStyles.None,
                       System.Globalization.CultureInfo.InvariantCulture, out uint key) && !ambiguousShapeIds.Contains(key) &&
                    !nativeShapeIds.TryAdd(key, shape.Id))
                {
                    nativeShapeIds.Remove(key);
                    ambiguousShapeIds.Add(key);
                }
            }
        }

        if (completeMasterMapping && slideParts.Count > 0)
        {
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existing = package.Parts.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in Items(Child(main, "sldMasterIdLst"), "sldMasterId"))
                if (RelationshipId(item) is { } key && package.Related(part, "slideMaster", key) is { } candidate &&
                    listed.Add(candidate) && existing.Contains(candidate) && !usedMasters.Contains(candidate))
                    notices.Add(new("PPT-UNUSED-MASTER", candidate, CompatibilityImpact.Information,
                        "源 PPTX 的幻灯片布局未引用此母版。"));
        }
        if (designs.Limited)
            notices.Add(Loss("PPT-MASTER", part, "部分母版装饰、效果或复杂占位符属性仅随原件保留。"));
        var pages = slides.Count == 0 ? [new Slide(package.Identity("slide:0"), "#FFFFFF", [])] : slides.ToImmutable();
        if (designs.Design is { } design)
        {
            var projection = new SlideDesignProjection(design);
            projection.ValidateSlides(pages);
            pages = projection.Resolve(pages, width);
        }
        sourceLayout = package.IdentityPart is null || package.IdentityIsReadable
            ? new(part, sourceSlides.ToImmutable(), orderInspector.Source(main, nativeSlideIds, pages.Length, sections, slideIds, opaqueShows),
                InspectPresentationSlideInsertion(package, part, main, designs.SourceLayouts, defaultLayoutPart, notesMasterPart), comments.Source()) : null;
        return new PresentationDocument(package.Identity("document"), pages, width, height)
            { Assets = images.Assets, MediaAssets = mediaReader.Assets, VisualAssets = visualReader.Assets,
                CommentThreads = comments.Result(), ViewSettings = view, Design = designs.Design,
                NotesPaper = ReadNotesPaper(main), NotesMaster = notesMaster, HandoutMaster = handoutMaster,
                CustomShows = shows, DefaultCustomShowId = defaultShow,
                Sections = sections };

        static XElement? MatchPlaceholder(XElement? candidates, XElement target) => candidates?.Elements().FirstOrDefault(shape =>
            SlideShapePlaceholder(shape) is { } candidate &&
            (Attr(target, "idx") is { } key ? Attr(candidate, "idx") == key : Attr(candidate, "type") == Attr(target, "type")));

        static string? Solid(XElement? container, XElement? theme)
        {
            var fill = Child(container, "solidFill");
            if (HexColor(Attr(Child(fill, "srgbClr"), "val")) is { } rgb)
                return rgb;
            string? name = Attr(Child(fill, "schemeClr"), "val");
            if (name is null)
                return null;
            name = name switch { "bg1" => "lt1", "bg2" => "lt2", "tx1" => "dk1", "tx2" => "dk2", _ => name };
            var themeColor = Child(theme, name);
            return HexColor(Attr(Child(themeColor, "srgbClr"), "val") ?? Attr(Child(themeColor, "sysClr"), "lastClr"));
        }
    }

    private static void WritePresentation(PackageWriter package, PresentationDocument document, DocumentFormat format)
    {
        const string part = "ppt/presentation.xml";
        bool hasNotes = document.NotesMaster is not null || document.Slides.Any(slide => slide.Notes.Length != 0);
        var notesPaper = document.NotesPaper ?? PresentationDocument.DefaultNotesPaper;
        var relations = new List<(string Id, string Type, string Target)>();
        var visualWriter = new SlideVisualWriter(package, document);
        var design = document.Design is { } catalog ? new PresentationDesignWriter(package, catalog, document.Assets, visualWriter) : null;
        var masters = design?.WriteMasterList(relations) ?? new XElement(P + "sldMasterIdLst",
            new XElement(P + "sldMasterId", new XAttribute("id", 2_147_483_648L), new XAttribute(R + "id", "rIdMaster")));
        if (design is null) relations.Add(("rIdMaster", "slideMaster", "slideMasters/slideMaster1.xml"));
        var slideNumbers = document.Slides.Select((slide, i) => (slide.Id, Number: i + 1)).ToDictionary(item => item.Id, item => item.Number);
        var slideList = new XElement(P + "sldIdLst");
        var showNumbers = new Dictionary<Guid, uint>();
        foreach (var show in document.CustomShows)
        {
            uint number = (uint)showNumbers.Count;
            showNumbers.Add(show.Id, number);
            package.Identity(CustomShowIdentity(number), show.Id);
        }
        var slideWriter = new PresentationSlideWriter(package, document, visualWriter, slideNumbers, showNumbers);
        for (int i = 0; i < document.Slides.Length; i++)
        {
            var slide = document.Slides[i];
            string id = $"rIdSlide{i + 1}";
            slideList.Add(new XElement(P + "sldId", new XAttribute("id", NativePresentationSlideId(i + 1)), new XAttribute(R + "id", id)));
            relations.Add((id, "slide", $"slides/slide{i + 1}.xml"));
            slideWriter.Write(slide, i, design?.LayoutTarget(slide) ?? "../slideLayouts/slideLayout1.xml");
        }
        if (hasNotes)
            WritePrintMaster(package, document, document.NotesMaster, true, design?.NotesThemeFile ?? "theme2.xml", visualWriter, relations);
        if (document.HandoutMaster is { } handout)
            WritePrintMaster(package, document, handout, false, "themeHandout.xml", visualWriter, relations);
        slideWriter.WriteAuthors(relations);
        WritePresentationShowSettings(package, document, showNumbers, relations);
        WritePresentationView(package, document.ViewSettings, relations);
        WritePresentationVba(package, document, format, relations);
        var defaults = document.Design?.DefaultParagraphs;
        // Presentation parts cannot own image relationships. Picture defaults are written on the masters.
        if (defaults is not null)
            defaults = defaults.ToImmutableDictionary(pair => pair.Key, pair =>
                pair.Value.Bullet?.Kind == SlideBulletKind.Picture ? pair.Value with { Bullet = null } : pair.Value);
        package.Main(part, PresentationPackageFormat.MainContentType(format), new XElement(P + "presentation", DeckNamespaces(),
            masters,
            hasNotes ? new XElement(P + "notesMasterIdLst", new XElement(P + "notesMasterId", new XAttribute(R + "id", "rIdNotes"))) : null,
            document.HandoutMaster is null ? null :
                new XElement(P + "handoutMasterIdLst", new XElement(P + "handoutMasterId", new XAttribute(R + "id", "rIdHandout"))),
            slideList, SlideSize(document.Width, document.Height),
            new XElement(P + "notesSz", new XAttribute("cx", Emu(notesPaper.Width)), new XAttribute("cy", Emu(notesPaper.Height))),
            WriteCustomShowList(P, document.CustomShows, showNumbers, id => $"rIdSlide{slideNumbers[id]}", R),
            defaults is { Count: > 0 } ? new XElement(P + "defaultTextStyle", WriteParagraphStyles(defaults)) : null,
            WritePresentationSections(document.Sections, slideNumbers)));
        package.Relationships(part, relations.ToArray());

        if (design is not null) return;
        const string master = "ppt/slideMasters/slideMaster1.xml", layout = "ppt/slideLayouts/slideLayout1.xml";
        package.Add(master, new XElement(P + "sldMaster", DeckNamespaces(), CommonSlide([], "#FFFFFF"), ColorMap(),
            new XElement(P + "sldLayoutIdLst", new XElement(P + "sldLayoutId", new XAttribute("id", 2_147_483_649L), new XAttribute(R + "id", "rId1"))),
            new XElement(P + "txStyles", new XElement(P + "titleStyle"), new XElement(P + "bodyStyle"), new XElement(P + "otherStyle"))), DeckMime + "slideMaster+xml");
        package.Relationships(master, ("rId1", "slideLayout", "../slideLayouts/slideLayout1.xml"), ("rId2", "theme", "../theme/theme1.xml"));
        package.Add(layout, new XElement(P + "sldLayout", DeckNamespaces(), new XAttribute("type", "blank"), new XAttribute("preserve", 1),
            CommonSlide([]), ColorMapOverride()), DeckMime + "slideLayout+xml");
        package.Relationships(layout, ("rId1", "slideMaster", "../slideMasters/slideMaster1.xml"));
        package.Add("ppt/theme/theme1.xml", DeckTheme(), ThemeMime);
    }

    internal static Dictionary<Guid, int> PresentationShapeNumbers(Slide slide) =>
        SlideObjectTree.All(slide.Objects).Select((item, index) => (item.Id, Number: index + 2))
            .ToDictionary(item => item.Id, item => item.Number);

    private sealed class PresentationSlideWriter(PackageWriter package, PresentationDocument document,
        SlideVisualWriter visualWriter, IReadOnlyDictionary<Guid, int> slideNumbers, IReadOnlyDictionary<Guid, uint> showNumbers)
    {
        private readonly PresentationCommentWriter _comments = new(document);
        private readonly PresentationMediaWriter _media = new(document);
        private readonly PresentationPageSize _notesPaper = document.NotesPaper ?? PresentationDocument.DefaultNotesPaper;
        private readonly IReadOnlyDictionary<Guid, Guid> _sectionTargets = PresentationZooms.SectionStarts(document);

        internal void Write(Slide slide, int i, string layoutTarget)
        {
            package.Identity($"slide:{i}", slide.Id);
            string target = $"slides/slide{i + 1}.xml", slidePart = "ppt/" + target;
            var slideRelations = new List<(string Id, string Type, string Target)>
            {
                ("rId1", "slideLayout", layoutTarget)
            };
            var external = new List<(string Id, string Type, string Target)>();
            var bulletWriter = new PresentationBulletWriter(package, document.Assets, slideRelations);
            var nativeShapeNumbers = PresentationShapeNumbers(slide);
            var objects = slide.Objects.Select(value => WriteObject(value));
            XElement WriteObject(SlideObject value, bool summaryItem = false)
            {
                int index = nativeShapeNumbers[value.Id] - 2;
                package.Identity($"slide:{i}:shape:{index}", value.Id);
                var fallbackAction = PresentationZooms.LinkFallback(value.ClickAction, _sectionTargets);
                var action = WriteSlideAction(fallbackAction, index, slideNumbers, showNumbers, slideRelations, external);
                if (value.Group is { } group)
                {
                    var pictureGroup = WriteShapeAccessibility(WriteGroup(value, group, index + 2, action,
                        group.Children.Select(child => WriteObject(child, value.IsZoomSummary))), value);
                    return value.IsZoomSummary ? WrapZoomSummary(value, group, pictureGroup) : pictureGroup;
                }
                if (value.Media is { } media)
                    return WriteShapeAccessibility(_media.Write(package, value, media, index + 2, action, slideRelations, external), value);
                if (value.Visual is { } visual)
                {
                    var artwork = visualWriter.Write(value, visual, index + 2, action, slideRelations);
                    return !summaryItem && value.ClickAction?.Zoom is { } vectorZoom
                        ? WrapZoomPicture(value, vectorZoom, artwork, slideNumbers) : artwork;
                }
                if (value.Kind == SlideObjectKind.Image && value.AssetId is not null)
                {
                    var picture = WriteRasterPicture(package, value, document.Assets, index + 2, action, slideRelations);
                    return !summaryItem && value.ClickAction?.Zoom is { } zoom ? WrapZoomPicture(value, zoom, picture, slideNumbers) : picture;
                }
                var shape = value.Chart is { } chart ? WriteSlideChart(package, value, chart, i + 1, index + 2, action, slideRelations)
                    : value.Table is { } table ? WriteSlideTable(value, table, index + 2, action, bulletWriter)
                    : value.Connector is { } connector ? WritePresentationConnector(value, connector, index + 2, action, nativeShapeNumbers)
                    : WriteSlideObject(value, index + 2, action: action, pictures: bulletWriter);
                var native = WriteShapeAccessibility(shape, value);
                return value.RichText?.EquationCount > 0 ? WrapSlideMath(native,
                    WriteShapeAccessibility(WriteSlideObject(value, index + 2, action: action, nativeEquations: false, pictures: bulletWriter), value)) : native;
            }
            var orderExtension = WriteSlideReadingOrder(slide);
            var rehearsalExtension = WriteSlideRehearsal(slide);
            bool showInheritedArtwork = slide.Design?.ShowMasterArtwork ?? document.Design is null;
            var slideRoot = new XElement(P + "sld", DeckNamespaces(),
                slide.Hidden ? new XAttribute("show", 0) : null,
                showInheritedArtwork ? null : new XAttribute("showMasterSp", 0),
                slide.Design is { } slideDesign ? DesignCommonSlide(objects, slideDesign.Background)
                    : CommonSlide(objects, slide.Background ?? (document.Design is null ? null : "#FFFFFF")),
                slide.Design is { } mapping ? DesignColorMapOverride(mapping.ColorMap, mapping.UseMasterColorMap) : ColorMapOverride(),
                WriteSlideTransition(slide.Transition), WriteSlideAnimations(slide, i, package),
                orderExtension is null && rehearsalExtension is null ? null : new XElement(P + "extLst", orderExtension, rehearsalExtension));
            package.Add(slidePart, slideRoot, DeckMime + "slide+xml");
            if (slide.Notes.Length != 0)
            {
                string notesPart = $"ppt/notesSlides/notesSlide{i + 1}.xml";
                slideRelations.Add(("rId2", "notesSlide", $"../notesSlides/notesSlide{i + 1}.xml"));
                var notes = (document.NotesMaster?.NotesBody ?? new PresentationMasterText
                {
                    PointSize = 12,
                    Bounds = new(_notesPaper.Width * .08, _notesPaper.Height * .54, _notesPaper.Width * .84, _notesPaper.Height * .38)
                }) with { Text = slide.Notes };
                package.Add(notesPart, new XElement(P + "notes", DeckNamespaces(), CommonSlide([WritePrintMasterField(notes, "body", 2)]), ColorMapOverride()), DeckMime + "notesSlide+xml");
                package.Relationships(notesPart, ("rId1", "notesMaster", "../notesMasters/notesMaster1.xml"), ("rId2", "slide", $"../{target}"));
            }
            _comments.WriteSlide(package, slide, i + 1, slideRelations);
            package.Relationships(slidePart, slideRelations, external);
        }

        internal void WriteAuthors(List<(string Id, string Type, string Target)> relations) => _comments.WriteAuthors(package, relations);

        internal string? WriteCopiedSlideComments(Slide slide, int index) => _comments.WriteSlide(package, slide, index + 1, []);
    }

    private static XAttribute[] DeckNamespaces() => [new(XNamespace.Xmlns + "p", P), new(XNamespace.Xmlns + "a", A), new(XNamespace.Xmlns + "r", R)];
    private static long Emu(double point) => (long)Math.Round(point * EmuPerPoint);

    private static XElement SlideSize(double width, double height)
    {
        long cx = Emu(width), cy = Emu(height);
        string type = (cx, cy) switch
        {
            (9_144_000, 6_858_000) => "screen4x3",
            (12_192_000, 6_858_000) or (9_144_000, 5_143_500) => "screen16x9",
            _ => "custom"
        };
        return new(P + "sldSz", new XAttribute("cx", cx), new XAttribute("cy", cy), new XAttribute("type", type));
    }

    private static XElement CommonSlide(IEnumerable<XElement> shapes, string? background = null)
        => DesignCommonSlide(shapes, background is null ? null : new SlidePaint(background));

    private static XElement DesignCommonSlide(IEnumerable<XElement> shapes, SlidePaint? background, string? name = null) => new(P + "cSld",
        name is null ? null : new XAttribute("name", name),
        background is not null ? new XElement(P + "bg", new XElement(P + "bgPr", DesignFill(background), new XElement(A + "effectLst"))) : null,
        new XElement(P + "spTree",
            new XElement(P + "nvGrpSpPr", new XElement(P + "cNvPr", new XAttribute("id", 1), new XAttribute("name", "")), new XElement(P + "cNvGrpSpPr"), new XElement(P + "nvPr")),
            new XElement(P + "grpSpPr", new XElement(A + "xfrm", XY("off", 0, 0), Ext("ext", 0, 0), XY("chOff", 0, 0), Ext("chExt", 0, 0))), shapes));

    private static XElement XY(string name, double x, double y) => new(A + name, new XAttribute("x", Emu(x)), new XAttribute("y", Emu(y)));
    private static XElement Ext(string name, double width, double height) => new(A + name, new XAttribute("cx", Emu(width)), new XAttribute("cy", Emu(height)));
    private static XElement SolidFill(string color) => new(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", ColorValue(color))));

    private static SlideObject ReadGroup(XElement shape, XElement? transform, ImmutableArray<SlideObject> children, Guid id, int index)
    {
        var childSpace = ReadGroupFrame(transform, "chOff", "chExt", SlideObjectTree.Frame(children));
        var frame = ReadGroupFrame(transform, "off", "ext", childSpace);
        string? name = Attr(SlideNonVisualProperties(shape), "name");
        if (!SlideObjectTree.ValidName(name)) name = $"组合 {index + 1}";
        return new(id, SlideObjectKind.Group, frame, Rotation: Number(Attr(transform, "rot")) / 60_000)
        {
            Group = new(name!, childSpace, children)
        };
    }

    private static LogicalBounds ReadGroupFrame(XElement? transform, string position, string size, LogicalBounds fallback)
    {
        var offset = Child(transform, position);
        var extent = Child(transform, size);
        return new(Number(Attr(offset, "x"), fallback.X * EmuPerPoint) / EmuPerPoint,
            Number(Attr(offset, "y"), fallback.Y * EmuPerPoint) / EmuPerPoint,
            Number(Attr(extent, "cx"), fallback.Width * EmuPerPoint) / EmuPerPoint,
            Number(Attr(extent, "cy"), fallback.Height * EmuPerPoint) / EmuPerPoint);
    }

    private static XElement WriteGroup(SlideObject item, SlideObjectGroup group, int id, XElement? action, IEnumerable<XElement> children)
    {
        var child = group.ChildBounds;
        var members = children.ToArray();
        var transform = DesignTransform(item.Bounds, item.Rotation != 0 ? item.Rotation : null, item.FlipHorizontal, item.FlipVertical)!;
        transform.Add(XY("chOff", child.X, child.Y), Ext("chExt", child.Width, child.Height));
        return new XElement(P + "grpSp",
            new XElement(P + "nvGrpSpPr",
                new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", group.Name), action),
                new XElement(P + "cNvGrpSpPr"), new XElement(P + "nvPr")),
            new XElement(P + "grpSpPr", transform, item.Effects?.Elements()), members, WriteDiagramExtension(group, members));
    }

    private static XElement WritePicture(SlideObject item, string? relationship, int id, XElement? action)
    {
        var bounds = Writes(item, SlideInheritedFormatting.Bounds) ? item.Bounds : null;
        var placeholder = item.Design is { PlaceholderIndex: { } index, PlaceholderType: { } type } ? WritePlaceholder(index, type) : null;
        double? rotation = (bounds is not null || Writes(item, SlideInheritedFormatting.Rotation)) &&
            (item.Rotation != 0 || placeholder is not null && bounds is null)
            ? item.Rotation : null;
        return new XElement(P + "pic",
            new XElement(P + "nvPicPr",
                new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", $"Picture {id - 1}"),
                    item.AlternateText.Length > 0 ? new XAttribute("descr", item.AlternateText) : null, action),
                new XElement(P + "cNvPicPr", new XElement(A + "picLocks", new XAttribute("noChangeAspect", 1))),
                new XElement(P + "nvPr", placeholder)),
            new XElement(P + "blipFill",
                new XElement(A + "blip", relationship is null ? null : new XAttribute(R + "embed", relationship),
                    item.PictureOpacity is < 1 and { } opacity ? new XElement(A + "alphaModFix", Percent("amt", opacity)) : null),
                item.Crop is { } crop ? new XElement(A + "srcRect", Percent("l", crop.Left), Percent("t", crop.Top),
                    Percent("r", crop.Right), Percent("b", crop.Bottom)) : null,
                new XElement(A + "stretch", new XElement(A + "fillRect"))),
            new XElement(P + "spPr",
                DesignTransform(bounds, rotation, item.FlipHorizontal, item.FlipVertical),
                WritePictureMask(item), item.Effects?.Elements()));

        static XAttribute Percent(string name, double value) => new(name, (int)Math.Round(value * 100_000));
    }

    private static XElement WriteSlideObject(SlideObject item, int id, string? placeholder = null, XElement? action = null,
        bool nativeEquations = true, PresentationBulletWriter? pictures = null)
    {
        var design = item.Design;
        var drawing = new XElement(P + "spPr",
            DesignTransform(Writes(item, SlideInheritedFormatting.Bounds) ? item.Bounds : null,
                Writes(item, SlideInheritedFormatting.Rotation) && (item.Rotation != 0 || !Writes(item, SlideInheritedFormatting.Bounds)) ? item.Rotation : null,
                item.FlipHorizontal, item.FlipVertical),
            new XElement(A + "prstGeom", new XAttribute("prst", item.Kind switch { SlideObjectKind.Ellipse => "ellipse", SlideObjectKind.Line => "line", _ => "rect" }),
                new XElement(A + "avLst")),
            Writes(item, SlideInheritedFormatting.Fill) ? DesignFill(design?.Fill ?? new SlidePaint(item.Fill)) : null,
            Writes(item, SlideInheritedFormatting.Line) ? new XElement(A + "ln",
                DesignFill(design?.Line ?? new SlidePaint(item.Stroke ?? (item.Kind == SlideObjectKind.Line ? item.Color : null)))) : null,
            item.Effects?.Elements());
        var textBox = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
        var paragraphs = item.Text.ReplaceLineEndings("\n").Split('\n').Select(line => new XElement(A + "p",
            new XElement(A + "pPr", Writes(item, SlideInheritedFormatting.Alignment) ? new XAttribute("algn", SlideAlignment(item.Alignment)) : null,
                WriteSlideLineSpacing(textBox)),
            new XElement(A + "r", WriteObjectRunProperties("rPr", item),
                Literal(A + "t", line))));
        var text = item.RichText is { } richText ? WriteRichSlideTextBody(item, textBox, richText, nativeEquations, pictures)
            : item.Text.Length == 0 && item.Kind != SlideObjectKind.Text && item.TextBox is null ? null : new XElement(P + "txBody",
            WriteSlideTextBox(item, textBox),
            new XElement(A + "lstStyle", WriteParagraphStyles(design?.Paragraphs, pictures: pictures)), paragraphs);
        return new XElement(P + "sp", new XElement(P + "nvSpPr",
            new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", item.Kind == SlideObjectKind.Text ? $"Text {id - 1}" : $"{item.Kind} {id - 1}"), action),
            new XElement(P + "cNvSpPr", item.Kind == SlideObjectKind.Text && design?.PlaceholderIndex is null ? new XAttribute("txBox", 1) : null),
            new XElement(P + "nvPr", design is { PlaceholderIndex: { } index, PlaceholderType: { } type } ? WritePlaceholder(index, type)
                : placeholder is not null ? WritePlaceholder(0, placeholder) : null)), drawing, text);
    }

    private static XElement ColorMapOverride() => new(P + "clrMapOvr", new XElement(A + "masterClrMapping"));
    private static XElement ColorMap() => new(P + "clrMap", new XAttribute("bg1", "lt1"), new XAttribute("tx1", "dk1"), new XAttribute("bg2", "lt2"), new XAttribute("tx2", "dk2"),
        Enumerable.Range(1, 6).Select(i => new XAttribute($"accent{i}", $"accent{i}")), new XAttribute("hlink", "hlink"), new XAttribute("folHlink", "folHlink"));

    private static XElement DeckTheme()
    {
        var colors = new XElement(A + "clrScheme", new XAttribute("name", "Jalium Works"),
            SlideDesignProjection.ColorSlots.Select(slot => new XElement(A + slot,
                new XElement(A + "srgbClr", new XAttribute("val", ColorValue(SlideDesignProjection.DefaultColors[slot]))))));
        XElement Font(string kind) => new(A + kind,
            new XElement(A + "latin", new XAttribute("typeface", SlideTextBox.DefaultLatinFont)),
            new XElement(A + "ea", new XAttribute("typeface", SlideTextBox.DefaultEastAsianFont)),
            new XElement(A + "cs", new XAttribute("typeface", SlideTextBox.DefaultLatinFont)));
        XElement SchemeFill() => new(A + "solidFill", new XElement(A + "schemeClr", new XAttribute("val", "phClr")));
        var fonts = new XElement(A + "fontScheme", new XAttribute("name", "Jalium Works"), Font("majorFont"), Font("minorFont"));
        var styles = new XElement(A + "fmtScheme", new XAttribute("name", "Jalium Works"),
            new XElement(A + "fillStyleLst", Enumerable.Range(0, 3).Select(_ => SchemeFill())),
            new XElement(A + "lnStyleLst", new[] { 6350, 12700, 19050 }.Select(w => new XElement(A + "ln", new XAttribute("w", w), SchemeFill()))),
            new XElement(A + "effectStyleLst", Enumerable.Range(0, 3).Select(_ => new XElement(A + "effectStyle", new XElement(A + "effectLst")))),
            new XElement(A + "bgFillStyleLst", Enumerable.Range(0, 3).Select(_ => SchemeFill())));
        return new XElement(A + "theme", new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute("name", "Jalium Works"),
            new XElement(A + "themeElements", colors, fonts, styles));
    }
}
