using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const double EmuPerPoint = 12_700;
    private const string DeckMime = "application/vnd.openxmlformats-officedocument.presentationml.";
    private const string ThemeMime = "application/vnd.openxmlformats-officedocument.theme+xml";

    private static PresentationDocument ReadPresentation(PackageReader package, string part, XElement main,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        ReadRehearsalShowSettings(package, part, notices);
        var view = ReadPresentationView(package, part, notices);
        var slideSize = Child(main, "sldSz");
        var width = Number(Attr(slideSize, "cx"), 960 * EmuPerPoint) / EmuPerPoint;
        var height = Number(Attr(slideSize, "cy"), 540 * EmuPerPoint) / EmuPerPoint;
        if (!package.UsesWorksIdentities)
            notices.Add(Loss("PPT-MASTER", part, "外部母版、布局继承和主题在编辑副本中仅保留当前可识别的对象样式。"));
        if (package.UsesWorksIdentities && package.Related(part, "notesMaster") is { } notesMaster &&
            package.Related(notesMaster, "theme") is { } notesTheme)
            _ = package.TryXml(notesTheme);
        var slides = ImmutableArray.CreateBuilder<Slide>();
        var tableStyles = package.Related(part, "tableStyles") is { } stylePart ? package.TryXml(stylePart) : null;
        var tableDefaults = Child(Child(Child(main, "defaultTextStyle"), "lvl1pPr"), "defRPr");
        long tableCells = 0;
        long chartCells = 0;
        int equations = 0;
        var assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        var assetsByPath = new Dictionary<string, RasterAsset>(StringComparer.OrdinalIgnoreCase);
        long assetBytes = 0;
        var slideParts = new List<(string Part, Guid Id)>();
        var slideIds = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var usedMasters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool completeMasterMapping = true;
        foreach (var item in Items(Child(main, "sldIdLst"), "sldId"))
        {
            package.CheckCancellation();
            var relationship = RelationshipId(item);
            var slidePart = relationship is null ? null : package.Related(part, "slide", relationship);
            if (slidePart is null)
                throw new InvalidDataException("演示文件含有缺失的幻灯片关系。");
            Guid id = package.Identity($"slide:{slideParts.Count}");
            if (!slideIds.TryAdd(slidePart, id)) throw new InvalidDataException("演示文件含有重复的幻灯片关系。");
            slideParts.Add((slidePart, id));
        }
        Guid[] slideOrder = slideParts.Select(entry => entry.Id).ToArray();
        var comments = new PresentationCommentReader(package, part, notices);
        var mediaReader = new PresentationMediaReader(package, notices);
        var visualReader = new SlideVisualReader(package, notices);
        foreach (var (slidePart, slideId) in slideParts)
        {
            package.CheckCancellation();
            var actionReader = new SlideActionReader(package, slidePart, slideIds, slideOrder, notices);
            var slide = package.Xml(slidePart);
            var mediaTiming = ReadSlideMediaTiming(slide);
            var content = Child(slide, "cSld");
            var tree = Child(content, "spTree");
            var layoutPath = package.Related(slidePart, "slideLayout");
            var layout = layoutPath is null ? null : package.TryXml(layoutPath);
            var masterPath = layoutPath is null ? null : package.Related(layoutPath, "slideMaster");
            var master = masterPath is null ? null : package.TryXml(masterPath);
            if (master is null || masterPath is null || master.Name.LocalName != "sldMaster" || layout?.Name.LocalName != "sldLayout" ||
                package.RelationshipTypes(slidePart).Count(type => type == "slideLayout") != 1 ||
                package.RelationshipTypes(layoutPath!).Count(type => type == "slideMaster") != 1) completeMasterMapping = false;
            else usedMasters.Add(masterPath);
            var themePath = masterPath is null ? null : package.Related(masterPath, "theme");
            var theme = themePath is null ? null : package.TryXml(themePath);
            var scheme = ChildrenDeep(theme, "clrScheme").FirstOrDefault();
            var colorMap = Child(Child(slide, "clrMapOvr"), "overrideClrMapping")
                ?? Child(Child(layout, "clrMapOvr"), "overrideClrMapping") ?? Child(master, "clrMap");
            var fontScheme = ChildrenDeep(theme, "fontScheme").FirstOrDefault();
            var tableReader = new PresentationTableReader(tableStyles, scheme, fontScheme, tableDefaults, colorMap);
            var layoutTree = Child(Child(layout, "cSld"), "spTree");
            var masterTree = Child(Child(master, "cSld"), "spTree");

            string? background = Solid(Child(Child(content, "bg"), "bgPr"), scheme)
                ?? Solid(Child(Child(Child(layout, "cSld"), "bg"), "bgPr"), scheme)
                ?? Solid(Child(Child(Child(master, "cSld"), "bg"), "bgPr"), scheme);
            if (tree?.Elements().Any(el => el.Name.LocalName is not ("nvGrpSpPr" or "grpSpPr" or "sp" or "cxnSp" or "pic") &&
                    SlideTableElement(el) is null && SlideChartElement(el) is null && NativeMathShape(el) is null &&
                    NativeModelShape(el) is null && ModelElement(el) is null) == true
                || Items(Child(slide, "extLst"), "ext").Any(extension =>
                    Attr(extension, "uri") is not (ReadingOrderExtensionUri or RehearsalExtensionUri)))
                notices.Add(Loss("PPT-OBJECTS", slidePart, "分组和其他高级对象可能无法呈现或随编辑副本保存。"));

            var shapes = ImmutableArray.CreateBuilder<SlideObject>();
            var nativeShapeIds = new Dictionary<uint, Guid>();
            var ambiguousShapeIds = new HashSet<uint>();
            int sourceIndex = -1;
            foreach (var shape in tree?.Elements().Select(element => NativeMathShape(element) ?? NativeModelShape(element) ?? element)
                         .Where(el => el.Name.LocalName is "sp" or "cxnSp" or "pic" ||
                             SlideTableElement(el) is not null || SlideChartElement(el) is not null || ModelElement(el) is not null) ?? [])
            {
                sourceIndex++;
                var properties = Child(shape, "spPr");
                var text = Child(shape, "txBody");
                var placeholder = Placeholder(shape);
                var fallback = placeholder is not null ? MatchPlaceholder(layoutTree, placeholder) ?? MatchPlaceholder(masterTree, placeholder) : null;
                var transform = Child(shape, "xfrm") ?? Child(properties, "xfrm") ?? Child(Child(fallback, "spPr"), "xfrm");
                var location = Child(transform, "off");
                var size = Child(transform, "ext");
                int index = sourceIndex;
                var bounds = new LogicalBounds(Number(Attr(location, "x"), 40 * EmuPerPoint) / EmuPerPoint,
                    Number(Attr(location, "y"), (25 + index * 60) * EmuPerPoint) / EmuPerPoint,
                    Math.Clamp(Number(Attr(size, "cx"), Math.Max(1, width - 80) * EmuPerPoint) / EmuPerPoint, 1, 14_400),
                    Math.Clamp(Number(Attr(size, "cy"), 55 * EmuPerPoint) / EmuPerPoint, 1, 14_400));
                if (SlideChartElement(shape) is { } chartElement)
                {
                    string identity = $"slide:{slides.Count}:shape:{index}";
                    try
                    {
                        var chart = ReadSlideChart(package, slidePart, chartElement, identity, notices);
                        if (chart is null)
                            throw new InvalidDataException("当前图表类型、数据或关系超出可编辑范围。");
                        chartCells += (long)chart.Categories.Length * (chart.Series.Length + 1);
                        if (chartCells > SlideChart.MaximumDocumentCells)
                            throw new InvalidDataException("演示文稿超出图表数据预算。");
                        AppendShape(shape, new SlideObject(package.Identity(identity), SlideObjectKind.Chart, bounds,
                            Rotation: Number(Attr(transform, "rot")) / 60_000)
                            { Chart = chart, ClickAction = actionReader.Read(shape) });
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
                        var (table, limited) = tableReader.Read(tableElement, SlideTable.MaximumDocumentCells - tableCells);
                        tableCells += (long)table.RowCount * table.ColumnCount;
                        if (limited || Attr(transform, "flipH") is "1" or "true" || Attr(transform, "flipV") is "1" or "true")
                            notices.Add(Loss("PPT-TABLE-STYLE", slidePart, "部分表格主题效果、混合文字格式或其他绘图属性仅随原件保留。"));
                        AppendShape(shape, new SlideObject(package.Identity($"slide:{slides.Count}:shape:{index}"), SlideObjectKind.Table,
                            bounds with { Width = table.Width, Height = table.Height },
                            Rotation: Number(Attr(transform, "rot")) / 60_000)
                            { Table = table, ClickAction = actionReader.Read(shape) });
                    }
                    catch (InvalidDataException error)
                    {
                        notices.Add(Loss("PPT-TABLE-GRID", slidePart, error.Message));
                    }
                    continue;
                }
                if (ModelElement(shape) is { } model)
                {
                    var (visual, posterPart) = visualReader.Model(shape, model, slidePart);
                    var poster = ReadPictureAsset(posterPart, true);
                    if (poster is not null || visual is not null)
                        AppendShape(shape, new SlideObject(package.Identity($"slide:{slides.Count}:shape:{index}"), SlideObjectKind.Image, bounds,
                            Rotation: Number(Attr(transform, "rot")) / 60_000, AssetId: poster?.Id)
                            { Visual = visual, ClickAction = actionReader.Read(shape) });
                    continue;
                }
                if (shape.Name.LocalName == "pic")
                {
                    var media = mediaReader.Read(shape, slidePart, mediaTiming);
                    var pictureFill = Child(shape, "blipFill");
                    var blip = Child(pictureFill, "blip");
                    var imageId = EmbedId(blip);
                    var imagePart = imageId is null ? null : package.Related(slidePart, "image", imageId);
                    var visual = media is null ? visualReader.Svg(blip, slidePart) : null;
                    var asset = imagePart?.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) == true && visual is not null
                        ? null : ReadPictureAsset(imagePart, media is null && visual is null || imageId is not null);
                    if (asset is null && media is null && visual is null) continue;
                    var region = Child(pictureFill, "srcRect");
                    var crop = region is null ? null : new ImageCrop(Number(Attr(region, "l")) / 100_000, Number(Attr(region, "t")) / 100_000,
                        Number(Attr(region, "r")) / 100_000, Number(Attr(region, "b")) / 100_000);
                    if (crop is { IsValid: false } || HasNonSvgBlipEffects(blip) ||
                        Attr(transform, "flipH") is "1" or "true" || Attr(transform, "flipV") is "1" or "true" || Child(pictureFill, "tile") is not null)
                        notices.Add(Loss("PPT-IMAGE-STYLE", imagePart ?? slidePart, "图片的高级效果、平铺、翻转或特殊裁剪需要在原件中保留。"));
                    bool nativePlayback = Attr(Child(SlideNonVisualProperties(shape), "hlinkClick"), "action") == "ppaction://media";
                    AppendShape(shape, new SlideObject(package.Identity($"slide:{slides.Count}:shape:{index}"),
                        media is null ? SlideObjectKind.Image : SlideObjectKind.Media, bounds,
                        Rotation: Number(Attr(transform, "rot")) / 60_000, AssetId: asset?.Id,
                        Crop: (asset is not null || visual is not null) && crop is { IsValid: true } ? crop : null)
                        { Media = media, Visual = visual, ClickAction = media is not null && nativePlayback ? null : actionReader.Read(shape) });
                    continue;
                }
                string? geometry = Attr(Child(properties, "prstGeom"), "prst");
                var kind = geometry switch
                {
                    "ellipse" => SlideObjectKind.Ellipse,
                    "line" => SlideObjectKind.Line,
                    _ when shape.Name.LocalName == "cxnSp" => SlideObjectKind.Line,
                    _ when Attr(Child(Child(shape, "nvSpPr"), "cNvSpPr"), "txBox") is "1" or "true" || placeholder is not null => SlideObjectKind.Text,
                    _ => SlideObjectKind.Rectangle
                };
                if (properties?.Elements().Any(el => el.Name.LocalName is "custGeom" or "gradFill" or "blipFill" or "pattFill" or "effectLst") == true ||
                    geometry is not (null or "rect" or "ellipse" or "line"))
                    notices.Add(Loss("PPT-SHAPE", slidePart, "自定义路径、渐变或特殊图形按基础几何显示。"));
                var defaults = SlideTextDefaultParagraph(text);
                var font = Child(defaults, "defRPr") ?? ChildrenDeep(text, "rPr").FirstOrDefault() ?? ChildrenDeep(text, "defRPr").FirstOrDefault();
                var align = ReadSlideTextAlignment(Attr(defaults ?? ChildrenDeep(text, "pPr").FirstOrDefault(), "algn")) ?? ParagraphAlignment.Left;
                var contentText = string.Join('\n', Items(text, "p").Select(para => string.Concat(para.Elements().Select(run =>
                    run.Name.LocalName == "br" ? "\n" : Child(run, "t")?.Value ?? ""))));
                var defaultTextSize = Attr(placeholder, "type") is "title" or "ctrTitle" ? 36 : 22;
                var color = Solid(font, scheme) ?? "#172A24";
                var fill = Solid(properties, scheme);
                var outline = Solid(Child(properties, "ln"), scheme);
                var textBox = ReadSlideTextBox(text, Child(fallback, "txBody"), font, fontScheme, kind, placeholder,
                    out bool limitedTextBox);
                var item = new SlideObject(package.Identity($"slide:{slides.Count}:shape:{index}"), kind, bounds, contentText,
                    Math.Clamp(Number(Attr(font, "sz"), defaultTextSize * 100) / 100, 1, 400), color, fill,
                    Attr(font, "b") is "1" or "true", outline, Number(Attr(transform, "rot")) / 60_000, align)
                    { TextBox = textBox, ClickAction = actionReader.Read(shape) };
                if (text is not null && kind is SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse &&
                    (HasRichSlideText(text) || textBox is { Columns: > 1 }))
                {
                    try
                    {
                        var rich = ReadSlideRichText(text, properties => Solid(properties, scheme), slidePart, notices, ref equations,
                            out bool limitedRich);
                        limitedTextBox |= limitedRich;
                        item = item.WithRichText(rich);
                    }
                    catch (InvalidDataException)
                    { limitedTextBox = true; }
                }
                if (limitedTextBox)
                    notices.Add(Loss("PPT-TEXT-BOX", slidePart, "部分复杂项目符号、字段、纵排、特殊文字效果或段落属性仅随原件保留。"));
                AppendShape(shape, item);
            }
            string notes = "";
            if (package.Related(slidePart, "notesSlide") is { } notesPart && package.TryXml(notesPart) is { } notesContent)
            {
                notes = string.Join('\n', ChildrenDeep(notesContent, "sp").Where(shape => Attr(Placeholder(shape), "type") == "body")
                    .SelectMany(shape => Items(Child(shape, "txBody"), "p"))
                    .Select(p => string.Concat(ChildrenDeep(p, "t").Select(t => t.Value))));
            }
            var transition = ReadSlideTransition(slide, slidePart, notices);
            var mediaObjects = shapes.Where(shape => shape.Media is not null).Select(shape => shape.Id).ToHashSet();
            var mediaIds = nativeShapeIds.Where(entry => mediaObjects.Contains(entry.Value))
                .Select(entry => entry.Key).ToHashSet();
            var animations = ReadSlideAnimations(slide, slidePart, slides.Count, nativeShapeIds, mediaIds, package, notices);
            slides.Add(new Slide(slideId, background ?? "#FFFFFF", shapes.ToImmutable(), notes, Attr(slide, "show") is "0" or "false")
            {
                Transition = transition,
                Animations = animations,
                Rehearsal = ReadSlideRehearsal(slide, transition, animations, slidePart, notices),
                ReadingOrder = ReadSlideReadingOrder(slide, nativeShapeIds, slidePart, notices)
            });
            comments.Read(slidePart, slideId);

            RasterAsset? ReadPictureAsset(string? imagePart, bool required)
            {
                if (imagePart is null)
                {
                    if (required) notices.Add(Loss("PPT-PICTURE", slidePart, "链接图片或封面仅随原件保留。"));
                    return null;
                }
                if (assetsByPath.TryGetValue(imagePart, out var existing)) return existing;
                RasterAsset asset;
                try { asset = package.ReadRaster(imagePart); }
                catch (Exception error) when (error is NotSupportedException or InvalidDataException)
                {
                    notices.Add(Loss("PPT-IMAGE-FORMAT", imagePart, error.Message));
                    return null;
                }
                if (!assets.ContainsKey(asset.Id))
                {
                    if (assetBytes + asset.Bytes.Length > RasterAsset.MaximumTotalBytes)
                    {
                        notices.Add(Loss("PPT-IMAGE-BUDGET", imagePart, "部分图片超出文档的资源预算，仅随原件保留。"));
                        return null;
                    }
                    assetBytes += asset.Bytes.Length;
                    assets.Add(asset.Id, asset);
                }
                assetsByPath.Add(imagePart, asset);
                return asset;
            }

            void AppendShape(XElement native, SlideObject shape)
            {
                var properties = SlideNonVisualProperties(native);
                shapes.Add(ReadShapeAccessibility(properties, shape));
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
        return new PresentationDocument(package.Identity("document"), slides.Count == 0
            ? [new Slide(package.Identity("slide:0"), "#FFFFFF", [])] : slides.ToImmutable(), width, height)
            { Assets = assets.ToImmutable(), MediaAssets = mediaReader.Assets, VisualAssets = visualReader.Assets,
                CommentThreads = comments.Result(), ViewSettings = view };

        static XElement? Placeholder(XElement shape) => Child(Child(Child(shape, "nvSpPr"), "nvPr"), "ph");
        static XElement? MatchPlaceholder(XElement? candidates, XElement target) => Items(candidates, "sp").FirstOrDefault(shape =>
            Placeholder(shape) is { } candidate &&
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

    private static void WritePresentation(PackageWriter package, PresentationDocument document)
    {
        const string part = "ppt/presentation.xml";
        bool hasNotes = document.Slides.Any(slide => slide.Notes.Length != 0);
        var relations = new List<(string Id, string Type, string Target)> { ("rIdMaster", "slideMaster", "slideMasters/slideMaster1.xml") };
        var slideNumbers = document.Slides.Select((slide, i) => (slide.Id, Number: i + 1)).ToDictionary(item => item.Id, item => item.Number);
        var slideList = new XElement(P + "sldIdLst");
        var comments = new PresentationCommentWriter(document);
        var mediaWriter = new PresentationMediaWriter(document);
        var visualWriter = new SlideVisualWriter(package, document);
        for (int i = 0; i < document.Slides.Length; i++)
        {
            var slide = document.Slides[i];
            package.Identity($"slide:{i}", slide.Id);
            string id = $"rIdSlide{i + 1}", target = $"slides/slide{i + 1}.xml", slidePart = "ppt/" + target;
            slideList.Add(new XElement(P + "sldId", new XAttribute("id", 256 + i), new XAttribute(R + "id", id)));
            relations.Add((id, "slide", target));
            var slideRelations = new List<(string Id, string Type, string Target)>
            {
                ("rId1", "slideLayout", "../slideLayouts/slideLayout1.xml")
            };
            var external = new List<(string Id, string Type, string Target)>();
            var objects = slide.Objects.Select((value, index) =>
            {
                package.Identity($"slide:{i}:shape:{index}", value.Id);
                var action = WriteSlideAction(value.ClickAction, index, slideNumbers, slideRelations, external);
                if (value.Media is { } media)
                    return WriteShapeAccessibility(mediaWriter.Write(package, value, media, index + 2, action, slideRelations, external), value);
                if (value.Visual is { } visual)
                    return visualWriter.Write(value, visual, index + 2, action, slideRelations);
                if (value.Kind == SlideObjectKind.Image && value.AssetId is { } assetId)
                {
                    string assetRelation = $"rIdImage{index + 1}";
                    string file = package.Raster("ppt/media", document.Assets[assetId]);
                    slideRelations.Add((assetRelation, "image", "../media/" + file));
                    return WriteShapeAccessibility(WritePicture(value, assetRelation, index + 2, action), value);
                }
                var shape = value.Chart is { } chart ? WriteSlideChart(package, value, chart, i + 1, index + 2, action, slideRelations)
                    : value.Table is { } table ? WriteSlideTable(value, table, index + 2, action) : WriteSlideObject(value, index + 2, action: action);
                var native = WriteShapeAccessibility(shape, value);
                return value.RichText?.EquationCount > 0 ? WrapSlideMath(native,
                    WriteShapeAccessibility(WriteSlideObject(value, index + 2, action: action, nativeEquations: false), value)) : native;
            });
            var orderExtension = WriteSlideReadingOrder(slide);
            var rehearsalExtension = WriteSlideRehearsal(slide.Rehearsal);
            var slideRoot = new XElement(P + "sld", DeckNamespaces(),
                slide.Hidden ? new XAttribute("show", 0) : null, CommonSlide(objects, slide.Background), ColorMapOverride(),
                WriteSlideTransition(slide.Transition), WriteSlideAnimations(slide, i, package),
                orderExtension is null && rehearsalExtension is null ? null : new XElement(P + "extLst", orderExtension, rehearsalExtension));
            package.Add(slidePart, slideRoot, DeckMime + "slide+xml");
            if (slide.Notes.Length != 0)
            {
                string notesPart = $"ppt/notesSlides/notesSlide{i + 1}.xml";
                slideRelations.Add(("rId2", "notesSlide", $"../notesSlides/notesSlide{i + 1}.xml"));
                var notes = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new LogicalBounds(44, 390, 450, 275), slide.Notes, 12);
                package.Add(notesPart, new XElement(P + "notes", DeckNamespaces(), CommonSlide([WriteSlideObject(notes, 2, "body")]), ColorMapOverride()), DeckMime + "notesSlide+xml");
                package.Relationships(notesPart, ("rId1", "notesMaster", "../notesMasters/notesMaster1.xml"), ("rId2", "slide", $"../{target}"));
            }
            comments.WriteSlide(package, slide, i + 1, slideRelations);
            package.Relationships(slidePart, slideRelations, external);
        }
        if (hasNotes)
        {
            relations.Add(("rIdNotes", "notesMaster", "notesMasters/notesMaster1.xml"));
            package.Add("ppt/notesMasters/notesMaster1.xml", new XElement(P + "notesMaster", DeckNamespaces(), CommonSlide([]), ColorMap()), DeckMime + "notesMaster+xml");
            // PowerPoint requires a separate theme part for notes and slide masters.
            package.Relationships("ppt/notesMasters/notesMaster1.xml", ("rId1", "theme", "../theme/theme2.xml"));
            package.Add("ppt/theme/theme2.xml", DeckTheme(), ThemeMime);
        }
        comments.WriteAuthors(package, relations);
        WriteRehearsalShowSettings(package, document, relations);
        WritePresentationView(package, document.ViewSettings, relations);
        package.Main(part, DeckMime + "presentation.main+xml", new XElement(P + "presentation", DeckNamespaces(),
            new XElement(P + "sldMasterIdLst", new XElement(P + "sldMasterId", new XAttribute("id", 2_147_483_648L), new XAttribute(R + "id", "rIdMaster"))),
            hasNotes ? new XElement(P + "notesMasterIdLst", new XElement(P + "notesMasterId", new XAttribute(R + "id", "rIdNotes"))) : null,
            slideList, new XElement(P + "sldSz", new XAttribute("cx", Emu(document.Width)), new XAttribute("cy", Emu(document.Height)), new XAttribute("type", "custom")),
            new XElement(P + "notesSz", new XAttribute("cx", Emu(540)), new XAttribute("cy", Emu(720)))));
        package.Relationships(part, relations.ToArray());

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

    private static XAttribute[] DeckNamespaces() => [new(XNamespace.Xmlns + "p", P), new(XNamespace.Xmlns + "a", A), new(XNamespace.Xmlns + "r", R)];
    private static long Emu(double point) => (long)Math.Round(point * EmuPerPoint);

    private static XElement CommonSlide(IEnumerable<XElement> shapes, string? background = null) => new(P + "cSld",
        background is not null ? new XElement(P + "bg", new XElement(P + "bgPr", SolidFill(background), new XElement(A + "effectLst"))) : null,
        new XElement(P + "spTree",
            new XElement(P + "nvGrpSpPr", new XElement(P + "cNvPr", new XAttribute("id", 1), new XAttribute("name", "")), new XElement(P + "cNvGrpSpPr"), new XElement(P + "nvPr")),
            new XElement(P + "grpSpPr", new XElement(A + "xfrm", XY("off", 0, 0), Ext("ext", 0, 0), XY("chOff", 0, 0), Ext("chExt", 0, 0))), shapes));

    private static XElement XY(string name, double x, double y) => new(A + name, new XAttribute("x", Emu(x)), new XAttribute("y", Emu(y)));
    private static XElement Ext(string name, double width, double height) => new(A + name, new XAttribute("cx", Emu(width)), new XAttribute("cy", Emu(height)));
    private static XElement SolidFill(string color) => new(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", ColorValue(color))));

    private static XElement WritePicture(SlideObject item, string? relationship, int id, XElement? action)
    {
        var bounds = item.Bounds;
        return new XElement(P + "pic",
            new XElement(P + "nvPicPr",
                new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", $"Picture {id - 1}"),
                    item.AlternateText.Length > 0 ? new XAttribute("descr", item.AlternateText) : null, action),
                new XElement(P + "cNvPicPr", new XElement(A + "picLocks", new XAttribute("noChangeAspect", 1))),
                new XElement(P + "nvPr")),
            new XElement(P + "blipFill",
                new XElement(A + "blip", relationship is null ? null : new XAttribute(R + "embed", relationship)),
                item.Crop is { } crop ? new XElement(A + "srcRect", Percent("l", crop.Left), Percent("t", crop.Top),
                    Percent("r", crop.Right), Percent("b", crop.Bottom)) : null,
                new XElement(A + "stretch", new XElement(A + "fillRect"))),
            new XElement(P + "spPr",
                new XElement(A + "xfrm", item.Rotation != 0 ? new XAttribute("rot", (int)Math.Round(item.Rotation % 360 * 60_000)) : null,
                    XY("off", bounds.X, bounds.Y), Ext("ext", bounds.Width, bounds.Height)),
                new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst"))));

        static XAttribute Percent(string name, double value) => new(name, (int)Math.Round(value * 100_000));
    }

    private static XElement WriteSlideObject(SlideObject item, int id, string? placeholder = null, XElement? action = null,
        bool nativeEquations = true)
    {
        var bounds = item.Bounds;
        var drawing = new XElement(P + "spPr",
            new XElement(A + "xfrm", item.Rotation != 0 ? new XAttribute("rot", (int)Math.Round(item.Rotation % 360 * 60_000)) : null,
                XY("off", bounds.X, bounds.Y), Ext("ext", bounds.Width, bounds.Height)),
            new XElement(A + "prstGeom", new XAttribute("prst", item.Kind switch { SlideObjectKind.Ellipse => "ellipse", SlideObjectKind.Line => "line", _ => "rect" }),
                new XElement(A + "avLst")),
            item.Fill is { } fill ? SolidFill(fill) : new XElement(A + "noFill"),
            new XElement(A + "ln", item.Stroke is { } outline ? SolidFill(outline) : item.Kind == SlideObjectKind.Line ? SolidFill(item.Color) : new XElement(A + "noFill")));
        var textBox = item.TextBox ?? SlideTextBox.DefaultFor(item.Kind);
        var paragraphs = item.Text.ReplaceLineEndings("\n").Split('\n').Select(line => new XElement(A + "p",
            new XElement(A + "pPr", new XAttribute("algn", item.Alignment switch
                { ParagraphAlignment.Center => "ctr", ParagraphAlignment.Right => "r", ParagraphAlignment.Justify => "just", _ => "l" }),
                WriteSlideLineSpacing(textBox)),
            new XElement(A + "r", new XElement(A + "rPr", new XAttribute("sz", (int)Math.Round(item.PointSize * 100)), new XAttribute("b", item.Bold ? 1 : 0),
                SolidFill(item.Color), WriteSlideFont("latin", textBox.LatinFont), WriteSlideFont("ea", textBox.EastAsianFont)),
                Literal(A + "t", line))));
        var text = item.RichText is { } richText ? WriteRichSlideTextBody(item, textBox, richText, nativeEquations)
            : item.Text.Length == 0 && item.Kind != SlideObjectKind.Text && item.TextBox is null ? null : new XElement(P + "txBody",
            WriteSlideTextBox(textBox),
            new XElement(A + "lstStyle"), paragraphs);
        return new XElement(P + "sp", new XElement(P + "nvSpPr",
            new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", item.Kind == SlideObjectKind.Text ? $"Text {id - 1}" : $"{item.Kind} {id - 1}"), action),
            new XElement(P + "cNvSpPr", item.Kind == SlideObjectKind.Text ? new XAttribute("txBox", 1) : null),
            new XElement(P + "nvPr", placeholder is not null ? new XElement(P + "ph", new XAttribute("type", placeholder)) : null)), drawing, text);
    }

    private static XElement ColorMapOverride() => new(P + "clrMapOvr", new XElement(A + "masterClrMapping"));
    private static XElement ColorMap() => new(P + "clrMap", new XAttribute("bg1", "lt1"), new XAttribute("tx1", "dk1"), new XAttribute("bg2", "lt2"), new XAttribute("tx2", "dk2"),
        Enumerable.Range(1, 6).Select(i => new XAttribute($"accent{i}", $"accent{i}")), new XAttribute("hlink", "hlink"), new XAttribute("folHlink", "folHlink"));

    private static XElement DeckTheme()
    {
        (string Key, string Color)[] palette =
        [
            ("dk1", "172A24"), ("lt1", "FFFFFF"), ("dk2", "365449"), ("lt2", "F3F6F3"), ("accent1", "247658"), ("accent2", "AD673F"),
            ("accent3", "4571A1"), ("accent4", "8B7BA5"), ("accent5", "636F55"), ("accent6", "CCAB60"), ("hlink", "2F6290"), ("folHlink", "6C5583")
        ];
        var colors = new XElement(A + "clrScheme", new XAttribute("name", "Jalium Works"), palette.Select(pair => new XElement(A + pair.Key,
            new XElement(A + "srgbClr", new XAttribute("val", pair.Color)))));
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
