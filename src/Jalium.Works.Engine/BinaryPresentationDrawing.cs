using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class BinaryPresentation
{
    private const ushort ArtGroupDocument = 0xf000, ArtPictureStore = 0xf001, ArtPage = 0xf002,
        ArtGroup = 0xf003, ArtShape = 0xf004, ArtPictureEntry = 0xf007, ArtGroupBounds = 0xf009, ArtShapeFlags = 0xf00a,
        ArtOptions = 0xf00b, ArtChildAnchor = 0xf00f, ArtPageAnchor = 0xf010, ArtClientData = 0xf011;
    private const ushort Placeholder = 3011, ClickContainer = 4082, ClickAtom = 4083;

    private sealed record DrawingContext(string Location, uint[] Palette, ImmutableArray<TextBlock> Outline, MasterSource? Master)
    {
        internal HashSet<int> UsedOutline { get; } = [];
    }

    private sealed partial class Reader
    {
        private void ReadImageStore()
        {
            var store = _document.Child(DrawingGroup).Child(ArtGroupDocument).Child(ArtPictureStore);
            _blipStore = store.Children.Take(8_193).ToArray();
            if (_blipStore.Length > 8_192) throw PptRecord.Invalid("图片目录数量");
        }

        private ImmutableArray<SlideObject> ReadDrawing(PptRecord page, DrawingContext context, string key, bool forMaster = false)
        {
            var root = page.Child(Drawing).Child(ArtPage).Child(ArtGroup);
            int seen = 0;
            return ReadGroupContents(root, null, 0);

            ImmutableArray<SlideObject> ReadGroupContents(PptRecord group, GroupSpace? space, int depth)
            {
                var result = ImmutableArray.CreateBuilder<SlideObject>();
                foreach (var node in group.Children.Skip(space.HasValue ? 1 : 0))
                {
                    _token.ThrowIfCancellationRequested();
                    if (++seen > SlideObjectTree.MaximumObjects) throw PptRecord.Invalid("幻灯片对象数量");
                    bool isGroup = node.Type == ArtGroup;
                    var shape = isGroup ? node.Child(ArtShape) : node;
                    if (shape.Type != ArtShape) { DrawLoss(context.Location); continue; }
                    var flags = shape.Child(ArtShapeFlags);
                    if (flags.Type == 0) { DrawLoss(context.Location); continue; }
                    uint spFlags = flags.UInt32(4);
                    if ((spFlags & (4 | 8 | 1024)) != 0 ||
                        forMaster && shape.Child(ArtClientData).Child(Placeholder).Type != 0) continue;
                    var props = ReadProperties(shape, context.Location);
                    var inherited = GetShapeDefault(props, context);
                    var frame = ReadFrame(shape, space) ?? ReadFrame(inherited, space);
                    var id = StableIds.From(_identity, $"{key}:shape:{seen}");
                    if (isGroup)
                    {
                        if (depth == SlideObjectTree.MaximumDepth || frame is null || shape.Child(ArtGroupBounds) is not { Type: ArtGroupBounds } coordinates)
                        {
                            DrawLoss(context.Location);
                            continue;
                        }
                        var child = GroupSpace.From(coordinates, frame);
                        if (IsTable(shape, context.Location) && !forMaster)
                        {
                            var table = ReadTable(node, frame, child, context);
                            if (table is not null)
                            {
                                result.Add(new SlideObject(id, SlideObjectKind.Table, frame, Rotation: Rotation(props), AlternateText: Alternate(props))
                                {
                                    Table = table, ClickAction = ReadClick(shape, context.Location)
                                });
                                continue;
                            }
                            Loss("PPT-BINARY-TABLE", context.Location, "部分旧式表格只能保留为可编辑的图形与文字。");
                        }
                        var members = ReadGroupContents(node, child, depth + 1);
                        if (members.IsEmpty) continue;
                        string name = props.String(0x0380);
                        result.Add(new SlideObject(id, SlideObjectKind.Group, frame, Rotation: Rotation(props), AlternateText: Alternate(props))
                        {
                            Group = new(SlideObjectTree.ValidName(name) ? name : "组合", new(0, 0, frame.Width, frame.Height), members),
                            FlipHorizontal = Flag(spFlags, 6), FlipVertical = Flag(spFlags, 7),
                            ClickAction = ReadClick(shape, context.Location)
                        });
                    }
                    else if (frame is not null)
                    {
                        var item = ReadShape(shape, flags.Instance, spFlags, frame, props, inherited, context, id);
                        if (item is not null) result.Add(item);
                    }
                    else
                    {
                        DrawLoss(context.Location);
                        if (ShapeText(shape, context) is { Text.Length: > 0 } text)
                        {
                            double top = Math.Min(_slideFrame.Height - 74, 34 + result.Count * 48);
                            var box = new LogicalBounds(36, top, _slideFrame.Width - 72, 64);
                            result.Add(new SlideObject(id, SlideObjectKind.Text, box).WithRichText(ReadRichText(text, context)));
                        }
                    }
                }
                return result.ToImmutable();
            }
        }

        private SlideObject? ReadShape(PptRecord shape, ushort preset, uint flags, LogicalBounds bounds, ShapeProperties local,
            PptRecord parent, DrawingContext context, Guid id)
        {
            var inherited = ReadProperties(parent, context.Location);
            var style = local.Over(inherited);
            string alternate = Alternate(local);
            var reference = shape.Child(ArtClientData).Child(ExternalObjectReference);
            bool hasMedia = (flags & 0x10) != 0 || reference.Type != 0;
            var media = ReadEmbeddedWave(reference, local.String(0x0380), context.Location);
            SlideAction? action = ReadClick(shape, context.Location, media is not null);
            if (media is not null)
            {
                var poster = style.Get(0x0104) is > 0 and var picture ? ReadImage(picture, context.Location) : null;
                return new SlideObject(id, SlideObjectKind.Media, bounds, Rotation: Rotation(style), AssetId: poster?.Id,
                    Crop: poster is null ? null : ReadCrop(style, context.Location), AlternateText: alternate)
                {
                    Media = media, ClickAction = action, FlipHorizontal = Flag(flags, 6), FlipVertical = Flag(flags, 7)
                };
            }
            if (hasMedia)
                Loss("PPT-BINARY-MEDIA", context.Location, "旧式嵌入对象、音视频或链接媒体将保留可用的静态预览。");
            if (style.Get(0x0104) is > 0 and var image)
            {
                var asset = ReadImage(image, context.Location);
                if (asset is null) return null;
                ImageCrop? crop = ReadCrop(style, context.Location);
                var shapeMask = preset switch
                {
                    3 => SlidePictureMask.Ellipse, 2 => SlidePictureMask.RoundedRectangle, _ => SlidePictureMask.Rectangle
                };
                return new SlideObject(id, SlideObjectKind.Image, bounds, Rotation: Rotation(style), AssetId: asset.Id,
                    Crop: crop, AlternateText: alternate)
                {
                    ClickAction = action, FlipHorizontal = Flag(flags, 6), FlipVertical = Flag(flags, 7), PictureMask = shapeMask
                };
            }

            var block = ShapeText(shape, context);
            var kind = preset switch
            {
                202 => SlideObjectKind.Text,
                1 => SlideObjectKind.Rectangle,
                3 => SlideObjectKind.Ellipse,
                20 or 32 => SlideObjectKind.Line,
                75 => SlideObjectKind.Image,
                _ => (SlideObjectKind?)null
            };
            if (kind == SlideObjectKind.Image)
            {
                Loss("PPT-BINARY-PICTURE", context.Location, "部分图片缺少可读取的嵌入数据。");
                return null;
            }
            if (kind is null)
            {
                DrawLoss(context.Location);
                // Retain the editable label even when the original geometry has no equivalent.
                if (block is not { Text.Length: > 0 }) return null;
                kind = SlideObjectKind.Text;
            }
            if (kind == SlideObjectKind.Line && block is { Text.Length: > 0 }) TextLoss(context.Location);
            var rich = block is { Text.Length: > 0 } && kind != SlideObjectKind.Line ? ReadRichText(block, context) : null;
            var font = rich?.Paragraphs[0].Runs.FirstOrDefault()?.Style ?? GetTextDefault(block?.Kind ?? 4, 0, context.Master, context.Palette).Font;
            string? fill = ReadFill(style, context, kind is SlideObjectKind.Rectangle or SlideObjectKind.Ellipse);
            string? stroke = ReadStroke(style, context, kind.Value);
            var line = kind == SlideObjectKind.Line;
            var item = new SlideObject(id, kind.Value, bounds, rich?.PlainText ?? "", font.PointSize ?? 24,
                font.Color ?? Color(context.Palette[1]), fill, font.Bold == true, stroke, Rotation(style),
                rich?.Paragraphs[0].Alignment ?? ParagraphAlignment.Left, AlternateText: alternate)
            {
                RichText = rich, TextBox = rich is null ? null : ReadTextBox(style, kind.Value, font, context.Location),
                ClickAction = action, FlipHorizontal = Flag(flags, 6), FlipVertical = Flag(flags, 7)
            };
            if (line && (style.Get(0x0303) is > 0 || style.Get(0x0304) is > 0))
                DrawLoss(context.Location);
            return item;
        }

        private RasterAsset? ReadImage(uint index, string location)
        {
            if (_images.TryGetValue(index, out var cached)) return cached;
            RasterAsset? result = null;
            try
            {
                if (index == 0 || index > _blipStore.Length) throw PptRecord.Invalid("图片引用");
                var entry = _blipStore[index - 1];
                if (entry.Type != ArtPictureEntry || entry.Data.Length < 36) throw PptRecord.Invalid("图片目录记录");
                int embedded = 36 + entry.Byte(33);
                PptRecord image;
                if (embedded < entry.Data.Length)
                    image = PptRecord.Read(entry.Data, embedded);
                else
                {
                    _pictures ??= _storage.Stream("Pictures", DocumentStore.MaximumFileBytes) ?? [];
                    uint offset = entry.UInt32(28);
                    if (offset > int.MaxValue) throw PptRecord.Invalid("图片位置");
                    image = PptRecord.Read(_pictures, (int)offset);
                }
                int skip = (image.Type, image.Instance) switch
                {
                    (0xf01d, 0x46a or 0x6e2) or (0xf01e, 0x6e0) => 17,
                    (0xf01d, 0x46b or 0x6e3) or (0xf01e, 0x6e1) => 33,
                    _ => throw new NotSupportedException("此旧版图片使用尚未转换的位图或矢量格式。")
                };
                if (image.Data.Length <= skip) throw PptRecord.Invalid("图片数据");
                var asset = RasterAsset.Read(image.Data.Span[skip..]);
                if (!_assets.TryGetValue(asset.Id, out result))
                {
                    if (_imageBytes + asset.Bytes.Length > RasterAsset.MaximumTotalBytes) throw PptRecord.Invalid("图片解码预算");
                    _assets.Add(asset.Id, result = asset);
                    _imageBytes += asset.Bytes.Length;
                }
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                Loss("PPT-BINARY-PICTURE", location, "部分旧版图片格式、缺失资源或外部图片仅随原件保留。");
            }
            _images.Add(index, result);
            return result;
        }

        private ImageCrop? ReadCrop(ShapeProperties style, string location)
        {
            double Part(ushort id) => unchecked((int)(style.Get(id) ?? 0)) / 65_536d;
            var crop = new ImageCrop(Part(0x0102), Part(0x0100), Part(0x0103), Part(0x0101));
            if (crop == new ImageCrop(0, 0, 0, 0)) return null;
            if (crop.IsValid) return crop;
            Loss("PPT-BINARY-CROP", location, "超出图片边缘的旧式裁剪无法等价转换。");
            return null;
        }

        private SlideAction? ReadClick(PptRecord shape, string location, bool playsEmbeddedMedia = false)
        {
            var data = shape.Child(ArtClientData);
            var container = data.Children.FirstOrDefault(node => node.Type == ClickContainer && node.Instance == 0);
            if (data.Children.Any(item => item.Type == ClickContainer && item.Instance != 0))
                Loss("PPT-BINARY-ACTION", location, "鼠标悬停动作仅随旧版 PPT 保留。");
            var atom = container.Child(ClickAtom);
            if (atom.Type == 0) return null;
            byte type = atom.Byte(8);
            if (type == 0 || type == 6 && playsEmbeddedMedia) return null;
            SlideAction? action = type == 3 ? atom.Byte(10) switch
            {
                1 => new(SlideActionKind.Next), 2 => new(SlideActionKind.Previous), 3 => new(SlideActionKind.First),
                4 => new(SlideActionKind.Last), 5 => new(SlideActionKind.LastViewed), 6 => new(SlideActionKind.EndShow), _ => null
            } : null;
            if (type == 4 && _links.TryGetValue(atom.UInt32(4), out var link))
            {
                var target = link.Location.TrimStart('#').Split(',', 2)[0];
                if (string.IsNullOrEmpty(link.Address) && uint.TryParse(target, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out uint id) && _slideIds.TryGetValue(id, out Guid slide))
                    action = new(SlideActionKind.Slide, slide);
                else if (new SlideAction(SlideActionKind.External, Address: link.Address) is { } external && external.TryBrowserTarget(out _))
                    action = external;
            }
            if (action is null)
                Loss("PPT-BINARY-ACTION", location, "部分旧式跳转、程序、宏或媒体动作仅随原件保留。");
            return action;
        }

        private string? ReadBackground(PptRecord page, DrawingContext context)
        {
            var background = page.Child(Drawing).Child(ArtPage).Children.FirstOrDefault(node => node.Type == ArtShape &&
                node.Child(ArtShapeFlags) is { Type: ArtShapeFlags } flags && Flag(flags.UInt32(4), 10));
            var format = ReadProperties(background, context.Location);
            return ReadFill(format, context, filledByDefault: true, defaultIndex: 0) ?? Color(context.Palette[0]);
        }

        private string? ReadFill(ShapeProperties style, DrawingContext context, bool filledByDefault, int defaultIndex = 4)
        {
            if (!(style.Boolean(0x01bf, 4) ?? filledByDefault)) return null;
            if (style.Get(0x0180) is > 0 || style.Get(0x0182) is < 65_536)
                Loss("PPT-BINARY-FILL", context.Location, "旧式渐变、图片或半透明填充将使用可编辑的纯色样式。");
            return DrawingColor(style.Get(0x0181), context.Palette) ?? Color(context.Palette[defaultIndex]);
        }

        private string? ReadStroke(ShapeProperties style, DrawingContext context, SlideObjectKind kind)
        {
            bool line = kind == SlideObjectKind.Line;
            if (!(style.Boolean(0x01ff, 3) ?? (kind is SlideObjectKind.Line or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse)))
                return null;
            if (style.Get(0x01cb) is { } width && Math.Abs(width / 12_700d - (line ? 1.25 : 1)) > .08 ||
                style.Get(0x01ce) is > 0 || style.Get(0x01d0) is > 0 || style.Get(0x01d1) is > 0 || style.Boolean(0x023f, 1) == true)
                Loss("PPT-BINARY-STROKE", context.Location, "部分旧版线宽、虚线、箭头或阴影将转换为可编辑的实线外观。");
            return DrawingColor(style.Get(0x01c0), context.Palette) ?? Color(context.Palette[1]);
        }

        private SlideTextBox ReadTextBox(ShapeProperties style, SlideObjectKind kind, SlideRunStyle font, string location)
        {
            var basis = SlideTextBox.DefaultFor(kind);
            double Inset(ushort key, double fallback) => style.Get(key) is { } value ? unchecked((int)value) / 12_700d : fallback;
            if (style.Get(0x0088) is > 0) TextLoss(location);
            return new(Inset(0x0081, basis.LeftInset), Inset(0x0082, basis.TopInset), Inset(0x0083, basis.RightInset),
                Inset(0x0084, basis.BottomInset), style.Get(0x0087) switch
                {
                    1 or 4 => SlideTextAnchor.Center, 2 or 5 => SlideTextAnchor.Bottom, _ => SlideTextAnchor.Top
                }, style.Get(0x0085) != 2, style.Boolean(0x00bf, 1) == true ? SlideTextFit.GrowShape : SlideTextFit.Default,
                LatinFont: font.LatinFont, EastAsianFont: font.EastAsianFont);
        }

        private ShapeProperties ReadProperties(PptRecord shape, string location)
        {
            try { return ShapeProperties.Read(shape.Child(ArtOptions)); }
            catch (InvalidDataException) { DrawLoss(location); return ShapeProperties.Empty; }
        }

        private static PptRecord GetShapeDefault(ShapeProperties props, DrawingContext context) =>
            context.Master is not null && props.Get(0x0301) is { } id ? context.Master.Shapes.GetValueOrDefault(id) : default;

        private void DrawLoss(string location) => Loss("PPT-BINARY-DRAWING", location,
            "部分自定义路径、组合位置或高级绘图属性无法等价转换。可识别的文字和图形会保留。");
    }

    private static string? DrawingColor(uint? raw, uint[] palette)
    {
        if (raw is not { } value) return null;
        if ((value & 0x0800_0000) != 0) return (value & 255) < palette.Length ? Color(palette[value & 255]) : null;
        return (value & 0x1300_0000) == 0 ? Color(value) : null;
    }

    private static string Alternate(ShapeProperties props)
    {
        var label = props.String(0x0381);
        return label.Length <= 4096 ? label : label[..4096];
    }

    private static double Rotation(ShapeProperties style) =>
        SlideObjectTree.NormalizeAngle(unchecked((int)(style.Get(4) ?? 0)) / 65_536d);

    private static LogicalBounds? ReadFrame(PptRecord shape, GroupSpace? group)
    {
        var child = shape.Child(ArtChildAnchor);
        if (group is { } map && child.Type != 0)
            return map.Project(ArtRectangle(child));
        var anchor = shape.Child(ArtPageAnchor);
        if (anchor.Type != ArtPageAnchor) return null;
        if (anchor.Data.Length == 8)
            return Bounds(anchor.Int16(2) / 8d, anchor.Int16(0) / 8d, anchor.Int16(4) / 8d, anchor.Int16(6) / 8d);
        if (anchor.Data.Length == 16)
            return Bounds(anchor.Int32(4) / 8d, anchor.Int32(0) / 8d, anchor.Int32(8) / 8d, anchor.Int32(12) / 8d);
        return null;
    }

    private static LogicalBounds? Bounds(double x1, double y1, double x2, double y2)
    {
        var bounds = new LogicalBounds(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(.001, Math.Abs(x2 - x1)), Math.Max(.001, Math.Abs(y2 - y1)));
        return SlideObjectTree.ValidFrame(bounds) ? bounds : null;
    }

    private static ArtRect ArtRectangle(PptRecord record) => record.Data.Length switch
    {
        16 => new(record.Int32(0), record.Int32(4), record.Int32(8), record.Int32(12)),
        8 => new(record.Int16(0), record.Int16(2), record.Int16(4), record.Int16(6)),
        _ => throw PptRecord.Invalid("组合坐标")
    };

    private readonly record struct ArtRect(int Left, int Top, int Right, int Bottom);

    private readonly record struct GroupSpace(ArtRect Local, double Horizontal, double Vertical)
    {
        internal static GroupSpace From(PptRecord local, LogicalBounds frame)
        {
            var bounds = ArtRectangle(local);
            return new(bounds, frame.Width / Math.Max(1, (double)bounds.Right - bounds.Left),
                frame.Height / Math.Max(1, (double)bounds.Bottom - bounds.Top));
        }

        internal LogicalBounds? Project(ArtRect rect) =>
            Bounds(Horizontal * ((double)rect.Left - Local.Left), Vertical * ((double)rect.Top - Local.Top),
                Horizontal * ((double)rect.Right - Local.Left), Vertical * ((double)rect.Bottom - Local.Top));
    }

    private sealed class ShapeProperties(Dictionary<ushort, (uint Value, ReadOnlyMemory<byte> Data)> values, ShapeProperties? lower = null)
    {
        internal static readonly ShapeProperties Empty = new([]);
        internal uint? Get(ushort key) => values.TryGetValue(key, out var entry) ? entry.Value : lower?.Get(key);
        internal ShapeProperties Over(ShapeProperties basis) => new(values, basis);
        internal bool? Boolean(ushort key, int bit) => values.TryGetValue(key, out var entry) && Flag(entry.Value, bit + 16)
            ? Flag(entry.Value, bit) : lower?.Boolean(key, bit);
        internal string String(ushort key) => values.TryGetValue(key, out var value) && value.Data.Length is > 0 and <= 8192 ?
            Unicode(value.Data) : "";

        internal static ShapeProperties Read(PptRecord source)
        {
            if (source.Type == 0) return Empty;
            var result = new Dictionary<ushort, (uint, ReadOnlyMemory<byte>)>(source.Instance);
            int payload = source.Instance * 6;
            if (payload > source.Data.Length) throw PptRecord.Invalid("绘图属性表");
            for (int index = 0; index < source.Instance; index++)
            {
                ushort flags = source.UInt16(index * 6);
                uint value = source.UInt32(index * 6 + 2);
                ReadOnlyMemory<byte> data = default;
                if ((flags & 0x8000) != 0)
                {
                    if (value > source.Data.Length - payload) throw PptRecord.Invalid("绘图属性数据");
                    data = source.Data.Slice(payload, (int)value);
                    payload += (int)value;
                }
                result.TryAdd((ushort)(flags & 0x3fff), (value, data));
            }
            return new(result);
        }
    }
}
