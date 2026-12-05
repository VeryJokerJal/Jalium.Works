using System.Collections.Immutable;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    private sealed partial class Reader
    {
        private ImmutableArray<SlideObject> ReadObjects(XElement root, StyleCatalog catalog, string location, string key,
            bool skipPlaceholders = false, XElement? master = null, Func<XElement, bool>? skipShape = null)
        {
            int sequence = 0;
            return ReadLayer(root, 0);

            ImmutableArray<SlideObject> ReadLayer(XElement container, int depth)
            {
                var result = ImmutableArray.CreateBuilder<SlideObject>();
                foreach (var (entry, index) in container.Elements().Select((entry, index) => (entry, index))
                    .OrderBy(entry => Integer(Value(entry.entry, Draw + "z-index"), entry.index)))
                {
                    _token.ThrowIfCancellationRequested();
                    if (entry.Name.Namespace == Presentation || entry.Name.Namespace == Svg || entry.Name.Namespace == Animation ||
                        entry.Name == Draw + "layer-set") continue;
                    var shape = entry.Name == Draw + "a" ? entry.Elements().FirstOrDefault() : entry;
                    if (shape is null || shape.Name.Namespace != Draw)
                    {
                        ShapeLoss(location);
                        continue;
                    }
                    if (skipPlaceholders && Value(shape, Presentation + "class") is not null ||
                        True(Value(shape, Presentation + "placeholder")) || skipShape?.Invoke(entry) == true) continue;
                    if (++sequence > SlideObjectTree.MaximumObjects)
                        throw new InvalidDataException("ODP 超出幻灯片对象数量预算。");
                    var id = Identity(shape, $"{key}:shape:{sequence}", "works-object-");
                    SlideObject? item;
                    if (shape.Name != Draw + "g")
                        item = ReadShape(shape, catalog, location, id, master);
                    else if (depth == SlideObjectTree.MaximumDepth)
                    {
                        ShapeLoss(location);
                        continue;
                    }
                    else
                    {
                        var members = ReadLayer(shape, depth + 1);
                        if (members.IsEmpty) continue;
                        var bounds = SlideObjectTree.Frame(members);
                        string name = Value(shape, Draw + "name") ?? "组合";
                        item = ApplyTransform(new SlideObject(id, SlideObjectKind.Group, bounds)
                        {
                            Group = new(SlideObjectTree.ValidName(name) ? name : "组合", bounds, members)
                        }, Value(shape, Draw + "transform"), location);
                    }
                    if (item is null) continue;
                    if (entry != shape && entry.Elements().Skip(1).Any()) ShapeLoss(location);
                    var action = ReadAction(shape, entry == shape ? null : entry, location);
                    result.Add(action is null ? item : item with { ClickAction = action });
                }
                return result.ToImmutable();
            }
        }

        private SlideObject? ReadShape(XElement shape, StyleCatalog catalog, string location, Guid id, XElement? master)
        {
            string? placeholder = Value(shape, Presentation + "class");
            var parent = placeholder is null ? null : master?.Elements(Draw + "frame").FirstOrDefault(frame =>
                Value(frame, Presentation + "class") == placeholder);
            var basis = parent is null ? Properties.Empty : ObjectStyle(parent, _masterStyles, Properties.Empty);
            var graphic = ObjectStyle(shape, catalog, basis);
            var paragraph = catalog.Get("paragraph", Value(shape, Draw + "text-style-name")).Over(graphic);
            string? name = Value(shape, Draw + "name");
            string alternate = shape.Element(Svg + "desc")?.Value ?? shape.Element(Svg + "title")?.Value ?? "";
            if (alternate.Length > 4096) { ShapeLoss(location); alternate = alternate[..4096]; }
            string? transform = Value(shape, Draw + "transform");
            var textBox = shape.Element(Draw + "text-box");
            double minimumHeight = Length(Value(textBox, Fo + "min-height"));
            var bounds = new LogicalBounds(
                Measure("x", 0), Measure("y", 0), Measure("width", 144), Measure("height", minimumHeight > 0 ? minimumHeight : 36));
            if (shape.Name == Draw + "circle" || shape.Name == Draw + "ellipse")
            {
                double radius = Measure("r", 0), rx = Measure("rx", radius), ry = Measure("ry", radius);
                if (rx > 0 && ry > 0 && Value(shape, Svg + "width") is null && Value(shape, Svg + "height") is null)
                    bounds = new(Measure("cx", rx) - rx, Measure("cy", ry) - ry, rx * 2, ry * 2);
            }
            if (!SlideObjectTree.ValidFrame(bounds)) throw new InvalidDataException("ODP 对象尺寸超出画布预算。");
            bounds = bounds with { Width = Math.Max(.001, bounds.Width), Height = Math.Max(.001, bounds.Height) };

            if (shape.Name == Draw + "line" || shape.Name == Draw + "connector")
            {
                if (shape.Name == Draw + "connector" && Value(shape, Draw + "type") != "line" ||
                    Value(shape, Draw + "start-shape") is not null || Value(shape, Draw + "end-shape") is not null ||
                    shape.Elements().Any(child => child.Name == Text + "p"))
                    Loss("ODP-CONNECTOR", location, "连接符的路径、附着或文字将转换为直线。");
                var matrix = Transform.Read(transform);
                if (matrix is null) ShapeLoss(location);
                var start = (matrix ?? Transform.Identity).At(Measure("x1", 0), Measure("y1", 0));
                var end = (matrix ?? Transform.Identity).At(Measure("x2", 0), Measure("y2", 0));
                return new SlideObject(id, SlideObjectKind.Line, LineFrame(start, end), Stroke: ReadStroke(graphic, location, line: true),
                    AlternateText: alternate)
                {
                    FlipHorizontal = end.X < start.X, FlipVertical = end.Y < start.Y
                };
            }

            SlideObject? item;
            if (shape.Name == Draw + "frame" && shape.Element(Table + "table") is { } table)
            {
                foreach (var image in shape.Elements(Draw + "image"))
                    _package.MarkRead(OpenDocumentPackage.ResourcePath(Value(image, Link + "href")));
                var editable = ReadTable(table, bounds, name, catalog, location);
                item = new SlideObject(id, SlideObjectKind.Table, bounds, AlternateText: alternate) { Table = editable };
            }
            else if (shape.Name == Draw + "frame" && shape.Element(Draw + "plugin") is { } plugin)
            {
                var poster = ReadPictures(shape, location);
                var media = ReadMedia(plugin, name, location);
                item = media is null ? Picture(id, bounds, alternate, graphic, poster) :
                    new SlideObject(id, SlideObjectKind.Media, bounds, AssetId: poster.Raster?.Id, AlternateText: alternate) { Media = media };
                if (media is not null && poster.Vector is not null)
                    Loss("ODP-MEDIA", location, "媒体的矢量封面仅随源文件保留。");
            }
            else if (shape.Name == Draw + "frame" && shape.Elements(Draw + "image").Any())
            {
                var pictures = ReadPictures(shape, location);
                if (shape.Elements().Any(child => child.Name == Draw + "object" || child.Name == Draw + "object-ole"))
                    Loss("ODP-EMBEDDED", location, "嵌入文档或图表将保留可用的静态预览图。");
                if (graphic[Fo + "clip"] is not (null or "auto") || graphic[Draw + "color-mode"] is not (null or "standard") ||
                    graphic[Draw + "opacity-name"] is not null || graphic[Draw + "gamma"] is { } gamma && Ratio(gamma) is not 1)
                    Loss("ODP-IMAGE-EFFECT", location, "部分图片裁剪、透明度渐变或颜色效果仅随源文件保留。");
                item = Picture(id, bounds, alternate, graphic, pictures);
            }
            else
            {
                var kind = ShapeKind(shape, textBox);
                if (kind is null)
                {
                    ShapeLoss(location);
                    if (!shape.Elements(Text + "p").Any() && textBox is null) return null;
                    kind = SlideObjectKind.Text;
                }
                if (Length(Value(shape, Draw + "corner-radius")) != 0 ||
                    (kind == SlideObjectKind.Ellipse && Value(shape, Draw + "kind") is not (null or "full")))
                    ShapeLoss(location);

                var formatted = ReadText(textBox ?? shape, paragraph, catalog, location);
                var font = formatted?.Paragraphs[0].Runs.FirstOrDefault()?.Style ?? ReadRunStyle(paragraph, catalog, location);
                var alignment = formatted?.Paragraphs[0].Alignment ?? Alignment(graphic[Draw + "textarea-horizontal-align"]) ?? ParagraphAlignment.Left;
                item = new SlideObject(id, kind.Value, bounds, formatted?.PlainText ?? "", font.PointSize ?? 24, font.Color ?? "#172A24",
                    ReadFill(graphic, location), font.Bold == true, ReadStroke(graphic, location), Alignment: alignment, AlternateText: alternate)
                {
                    TextBox = formatted is null ? null : ReadTextBox(graphic, catalog, location), RichText = formatted
                };
            }
            return item is null ? null : ApplyTransform(item, transform, location);

            double Measure(string component, double fallback) => Length(Value(shape, Svg + component) ??
                (transform is null ? Value(parent, Svg + component) : null), fallback);
        }

        private static Properties ObjectStyle(XElement shape, StyleCatalog catalog, Properties basis) =>
            catalog.Get("presentation", Value(shape, Presentation + "style-name"), defaults: false)
                .Over(catalog.Get("graphic", Value(shape, Draw + "style-name")).Over(basis));

        private static SlideObjectKind? ShapeKind(XElement shape, XElement? textBox)
        {
            if (shape.Name == Draw + "frame" && textBox is not null) return SlideObjectKind.Text;
            if (shape.Name == Draw + "rect") return SlideObjectKind.Rectangle;
            if (shape.Name == Draw + "ellipse" || shape.Name == Draw + "circle") return SlideObjectKind.Ellipse;
            return shape.Name == Draw + "custom-shape" && shape.Element(Draw + "enhanced-geometry") is { } geometry
                ? EnhancedGeometry.Identify(geometry) : null;
        }

        private static SlideObject? Picture(Guid id, LogicalBounds bounds, string alternate, Properties style,
            (RasterAsset? Raster, SlideVisualAsset? Vector) picture)
        {
            if (picture is (null, null)) return null;
            return new SlideObject(id, SlideObjectKind.Image, bounds, AssetId: picture.Raster?.Id, AlternateText: alternate)
            {
                Visual = picture.Vector is { } vector ? new(SlideVisualKind.Svg, vector.Id) : null,
                PictureOpacity = Ratio(style[Draw + "opacity"]) is >= 0 and < 1 and var opacity ? opacity : null
            };
        }

        private (RasterAsset? Raster, SlideVisualAsset? Vector) ReadPictures(XElement frame, string location)
        {
            RasterAsset? raster = null;
            SlideVisualAsset? vector = null;
            foreach (var image in frame.Elements(Draw + "image"))
            {
                string? source = Value(image, Link + "href");
                string? path = OpenDocumentPackage.ResourcePath(source);
                bool isSvg = path?.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) == true ||
                    Value(image, Draw + "mime-type") == "image/svg+xml";
                try
                {
                    if (isSvg && path is not null)
                    {
                        if (!_vectors.TryGetValue(path, out var asset))
                        {
                            var bytes = _package.Resource(path, SlideVisualAsset.MaximumSvgBytes);
                            asset = bytes is null ? null : SlideVisualAsset.ReadSvg(bytes);
                            if (asset is not null && !_visuals.ContainsKey(asset.Id))
                            {
                                if (_visualBytes + asset.Bytes.Length > SlideVisualAsset.MaximumTotalBytes)
                                    throw new InvalidDataException("ODP 矢量资源超出读取预算。");
                                _visuals.Add(asset.Id, asset);
                                _visualBytes += asset.Bytes.Length;
                            }
                            _vectors[path] = asset;
                        }
                        vector ??= asset;
                    }
                    else if (path is not null)
                    {
                        if (!_pictures.TryGetValue(path, out var asset))
                        {
                            var bytes = _package.Resource(path, RasterAsset.MaximumImageBytes);
                            asset = bytes is null ? null : RasterAsset.Read(bytes);
                            if (asset is not null) RetainPicture(asset);
                            _pictures[path] = asset;
                        }
                        raster ??= asset;
                    }
                    else if (source is null && image.Element(Office + "binary-data") is { } inline)
                    {
                        string data = inline.Value;
                        if (data.Length > (RasterAsset.MaximumImageBytes + 2) / 3 * 4 + 8192)
                            throw new InvalidDataException("ODP 内嵌图片超出读取预算。");
                        var asset = RasterAsset.Read(Convert.FromBase64String(data));
                        RetainPicture(asset);
                        raster ??= asset;
                    }
                    else
                        PictureLoss();
                }
                catch (Exception error) when (error is NotSupportedException or FormatException or InvalidDataException)
                {
                    PictureLoss();
                }
            }
            if (raster is null && vector is null && frame.Elements(Draw + "image").Any()) PictureLoss();
            return (raster, vector);

            void PictureLoss() => Loss("ODP-IMAGE", location, "未能读取部分图片或图片版本。外部链接不会自动访问，兼容预览可用时会保留。");
        }

        private void RetainPicture(RasterAsset asset)
        {
            if (_assets.ContainsKey(asset.Id)) return;
            if (_imageBytes + asset.Bytes.Length > RasterAsset.MaximumTotalBytes)
                throw new InvalidDataException("ODP 图片资产超出读取预算。");
            _assets.Add(asset.Id, asset);
            _imageBytes += asset.Bytes.Length;
        }

        private SlideMedia? ReadMedia(XElement plugin, string? name, string location)
        {
            if (OpenDocumentPackage.ResourcePath(Value(plugin, Link + "href")) is not { } path)
            {
                MediaLoss();
                return null;
            }
            try
            {
                if (!_mediaParts.TryGetValue(path, out var asset))
                {
                    var data = _package.Resource(path, SlideMediaAsset.MaximumFileBytes);
                    asset = data is null ? null : SlideMediaAsset.Create(data, path);
                    if (asset is not null && !_media.ContainsKey(asset.Id))
                    {
                        if (_mediaBytes + asset.Bytes.Length > SlideMediaAsset.MaximumDocumentBytes || _media.Count == SlideMediaAsset.MaximumAssets)
                            throw new InvalidDataException("ODP 媒体超出嵌入预算。");
                        _media.Add(asset.Id, asset);
                        _mediaBytes += asset.Bytes.Length;
                    }
                    _mediaParts[path] = asset;
                }
                if (asset is not null)
                {
                    if (plugin.Elements(Draw + "param").Any()) MediaLoss();
                    string label = SlideObjectTree.ValidName(name) ? name! : Path.GetFileName(path);
                    return new(asset.Kind, SlideObjectTree.ValidName(label) ? label : "嵌入媒体", asset.Id);
                }
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException) { }
            MediaLoss();
            return null;

            void MediaLoss() => Loss("ODP-MEDIA", location, "部分媒体、外部链接或播放参数不能等价转换。");
        }

        private SlideAction? ReadAction(XElement shape, XElement? wrapper, string location)
        {
            var listeners = shape.Element(Office + "event-listeners");
            var listener = listeners?.Elements(Presentation + "event-listener").FirstOrDefault();
            string? eventName = Value(listener, Script + "event-name");
            string? kind = eventName is null or "dom:click" ? Value(listener, Presentation + "action") : null;
            string? href = Value(wrapper ?? listener, Link + "href");
            var action = kind switch
            {
                "next-page" => new SlideAction(SlideActionKind.Next),
                "previous-page" => new SlideAction(SlideActionKind.Previous),
                "first-page" => new SlideAction(SlideActionKind.First),
                "last-page" => new SlideAction(SlideActionKind.Last),
                "last-visited-page" => new SlideAction(SlideActionKind.LastViewed),
                "stop" => new SlideAction(SlideActionKind.EndShow),
                _ => null
            };
            if (action is null && href is { Length: > 1 and <= 4096 } && (wrapper is not null || kind is "show" or "execute"))
            {
                if (href.StartsWith('#'))
                {
                    if (_targets.GetValueOrDefault(Uri.UnescapeDataString(href[1..])) is { } target)
                        action = new(SlideActionKind.Slide, target);
                }
                else
                {
                    var external = new SlideAction(SlideActionKind.External, Address: href);
                    if (external.TryBrowserTarget(out _)) action = external;
                }
            }
            if ((listeners is not null || wrapper is not null) && action is null || listeners?.Elements().Skip(1).Any() == true)
                Loss("ODP-ACTION", location, "宏、嵌入程序或无法解析的跳转动作仅随原文件保留。");
            return action;
        }

        private SlideObject ApplyTransform(SlideObject item, string? raw, string location)
        {
            if (string.IsNullOrWhiteSpace(raw)) return item;
            var transform = Transform.Read(raw);
            if (transform is not { } matrix)
            {
                ShapeLoss(location);
                return item;
            }
            var frame = item.Bounds;
            double sx = Math.Sqrt(matrix.A * matrix.A + matrix.B * matrix.B);
            double sy = Math.Sqrt(matrix.C * matrix.C + matrix.D * matrix.D);
            if (sx <= 0 || sy <= 0 || Math.Abs((matrix.A * matrix.C + matrix.B * matrix.D) / (sx * sy)) > .0001)
            {
                ShapeLoss(location);
                return item;
            }
            var (x, y) = matrix.At(frame.X + frame.Width / 2, frame.Y + frame.Height / 2);
            var adjusted = new LogicalBounds(x - frame.Width * sx / 2, y - frame.Height * sy / 2, frame.Width * sx, frame.Height * sy);
            if (!SlideObjectTree.ValidFrame(adjusted) || item.Kind != SlideObjectKind.Group && (adjusted.Width <= 0 || adjusted.Height <= 0))
                throw new InvalidDataException("ODP 对象变换超出画布预算。");
            return item with
            {
                Bounds = adjusted, Rotation = SlideObjectTree.NormalizeAngle(Math.Atan2(matrix.B, matrix.A) * 180 / Math.PI),
                FlipVertical = matrix.A * matrix.D - matrix.B * matrix.C < 0
            };
        }

        private string? ReadFill(Properties properties, string location)
        {
            string? type = properties[Draw + "fill"];
            if (type == "none") return null;
            if (type is not (null or "solid") || properties[Draw + "opacity-name"] is not null ||
                Ratio(properties[Draw + "opacity"]) is < 1)
                Loss("ODP-FILL", location, "渐变、底纹、填充图片或半透明填充会转换为当前可编辑的纯色样式。");
            return Color(properties[Draw + "fill-color"]);
        }

        private string? ReadStroke(Properties properties, string location, bool line = false)
        {
            var kind = properties[Draw + "stroke"];
            if (kind == "none" && !line) return null;
            var color = Color(properties[Svg + "stroke-color"]);
            double width = Length(properties[Svg + "stroke-width"], line ? 1.25 : 1);
            if (kind is not (null or "solid") || Ratio(properties[Svg + "stroke-opacity"]) is < 1 ||
                properties[Draw + "marker-start"] is { Length: > 0 } || properties[Draw + "marker-end"] is { Length: > 0 } ||
                color is not null && Math.Abs(width - (line ? 1.25 : 1)) > .05 || properties[Draw + "shadow"] is "true" or "visible")
                Loss("ODP-STROKE", location, "自定义线宽、虚线、箭头或阴影将转换为可编辑的实线外观。");
            return color;
        }

        private void ShapeLoss(string location) => Loss("ODP-SHAPE", location, "部分自定义几何、嵌入对象或变换不能等价编辑。");
    }

    private static string[] Words(string? source) => source?.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static LogicalBounds LineFrame((double X, double Y) start, (double X, double Y) end) => new(
        Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Max(.001, Math.Abs(end.X - start.X)), Math.Max(.001, Math.Abs(end.Y - start.Y)));

    private readonly record struct Transform(double A, double B, double C, double D, double X, double Y)
    {
        internal static readonly Transform Identity = new(1, 0, 0, 1, 0, 0);
        internal (double X, double Y) At(double x, double y) => (A * x + C * y + X, B * x + D * y + Y);

        private Transform Then(Transform other) => new(other.A * A + other.C * B, other.B * A + other.D * B,
            other.A * C + other.C * D, other.B * C + other.D * D, other.A * X + other.C * Y + other.X, other.B * X + other.D * Y + other.Y);

        internal static Transform? Read(string? raw)
        {
            if (raw is null) return Identity;
            if (raw.Length > 4096) return null;
            var result = Identity;
            var rest = raw.AsSpan().Trim();
            while (!rest.IsEmpty)
            {
                int open = rest.IndexOf('('), close = rest.IndexOf(')');
                if (open <= 0 || close <= open) return null;
                var name = rest[..open].Trim().ToString();
                var args = Words(rest[(open + 1)..close].ToString());
                var next = name switch
                {
                    "translate" when args.Length is 1 or 2 => new Transform(1, 0, 0, 1,
                        Length(args[0], double.NaN), args.Length == 1 ? 0 : Length(args[1], double.NaN)),
                    "scale" when args.Length is 1 or 2 => new Transform(Number(args[0], double.NaN), 0, 0,
                        Number(args[^1], double.NaN), 0, 0),
                    "rotate" when args.Length == 1 => Rotation(args[0]),
                    "matrix" when args.Length == 6 => new Transform(Number(args[0], double.NaN), Number(args[1], double.NaN),
                        Number(args[2], double.NaN), Number(args[3], double.NaN), Length(args[4], double.NaN), Length(args[5], double.NaN)),
                    _ => new Transform(double.NaN, 0, 0, 1, 0, 0)
                };
                result = result.Then(next);
                rest = rest[(close + 1)..].Trim().TrimStart(',').Trim();
            }
            return double.IsFinite(result.A) && double.IsFinite(result.B) && double.IsFinite(result.C) &&
                double.IsFinite(result.D) && double.IsFinite(result.X) && double.IsFinite(result.Y) ? result : null;
        }

        private static Transform Rotation(string value)
        {
            // Impress and PowerPoint serialize bare rotation angles as counterclockwise radians.
            var (sin, cos) = Math.SinCos(value.EndsWith("deg", StringComparison.Ordinal)
                ? -Number(value[..^3], double.NaN) * Math.PI / 180 : -Number(value.TrimEnd('r', 'a', 'd'), double.NaN));
            return new(cos, sin, -sin, cos, 0, 0);
        }
    }
}
