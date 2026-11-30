using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class BinaryPresentation
{
    private sealed record MasterSource(uint NativeId, Guid Id, Guid LayoutId, string Name, uint[] Palette, string Background,
        Dictionary<uint, PptRecord> Shapes, Dictionary<(uint Kind, int Level), TextDefaults> Styles, ImmutableArray<SlideObject> Artwork);

    private sealed partial class Reader
    {
        private void ReadMasters(ImmutableArray<SlideSource> list)
        {
            var sources = new Dictionary<uint, SlideSource>();
            foreach (var source in list)
                if (!sources.TryAdd(source.Id, source)) throw PptRecord.Invalid("母版标识");
            var visiting = new HashSet<uint>();
            foreach (var source in list) _ = ReadMaster(source, 0);

            MasterSource ReadMaster(SlideSource source, int depth)
            {
                _token.ThrowIfCancellationRequested();
                if (_masters.TryGetValue(source.Id, out var loaded)) return loaded;
                if (depth == 16 || !visiting.Add(source.Id)) throw PptRecord.Invalid("母版引用链");
                var master = Resolve(source.PersistId, MainMasterContainer, SlideContainer);
                var atom = master.Child(SlideAtom);
                uint parentId = atom.Type == 0 ? 0 : atom.UInt32(12);
                ushort flags = atom.Type == 0 ? (ushort)0 : atom.UInt16(20);
                var parent = parentId == 0 || !sources.TryGetValue(parentId, out var linked) ? null : ReadMaster(linked, depth + 1);
                string name = Unicode(master.Children.FirstOrDefault(item => item.Type == CString && item.Instance == 2).Data);
                if (!SlideObjectTree.ValidName(name)) name = $"母版 {_masters.Count + 1}";
                string location = $"母版 {name}";
                if (parentId != 0 && parent is null) Loss("PPT-BINARY-MASTER", location, "此母版的上级关系仅随源文件保留。");
                var palette = parent is not null && (flags & 2) != 0 ? parent.Palette : Scheme(master, parent?.Palette);
                var context = new DrawingContext(location, palette, ReadOutline(source.Text), parent);
                var background = parent is not null && (flags & 4) != 0 ? parent.Background : ReadBackground(master, context) ?? Color(palette[0]);
                var shapes = parent is null ? new Dictionary<uint, PptRecord>() : new Dictionary<uint, PptRecord>(parent.Shapes);
                var layer = master.Child(Drawing).Child(ArtPage).Child(ArtGroup);
                foreach (var shape in DrawingShapes(layer))
                {
                    var data = shape.Child(ArtShapeFlags);
                    if (data.Type != 0) shapes[data.UInt32(0)] = shape;
                }
                var styles = parent is null ? new Dictionary<(uint, int), TextDefaults>() : new(parent.Styles);
                foreach (var (key, style) in ReadTextDefaults(master, palette, location, parent)) styles[key] = style;
                var provisional = new MasterSource(source.Id, Identity("master", source.Id), Identity("layout", source.Id),
                    name, palette, background, shapes, styles, []);
                var local = ReadDrawing(master, context with { Master = provisional }, $"master:{source.Id}", forMaster: true);
                if (local.Any(item => item.Group is not null || item.ClickAction is not null))
                    Loss("PPT-BINARY-MASTER-DRAWING", location, "母版中的组合会按当前位置展开，母版对象动作仅随源文件保留。");
                var artwork = SlideObjectTree.Project(local).Where(item => item.Kind is
                    SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse or SlideObjectKind.Line or SlideObjectKind.Image)
                    .Select(item => item with { ClickAction = null }).ToImmutableArray();
                if (parent is not null && (flags & 1) != 0) artwork = parent.Artwork.AddRange(artwork);
                if (artwork.Length > SlideObjectTree.MaximumObjects) throw PptRecord.Invalid("母版对象数量");
                var value = provisional with { Artwork = artwork };
                _masters.Add(source.Id, value);
                visiting.Remove(source.Id);
                return value;
            }
        }

        private PresentationDesign? BuildDesign()
        {
            if (_masters.Count == 0) return null;
            var themes = ImmutableArray.CreateBuilder<SlideThemeDesign>(_masters.Count);
            var masters = ImmutableArray.CreateBuilder<SlideMasterDesign>(_masters.Count);
            var layouts = ImmutableArray.CreateBuilder<SlideLayoutDesign>(_masters.Count);
            foreach (var master in _masters.Values)
            {
                var scheme = master.Palette;
                Guid themeId = Identity("theme", master.NativeId);
                var colors = SlideDesignProjection.DefaultColors.SetItems(new Dictionary<string, string>
                {
                    ["lt1"] = Color(scheme[0]), ["lt2"] = Color(scheme[2]), ["dk1"] = Color(scheme[1]), ["dk2"] = Color(scheme[3]),
                    ["accent1"] = Color(scheme[4]), ["accent2"] = Color(scheme[5]), ["accent3"] = Color(scheme[6]), ["accent4"] = Color(scheme[7]),
                    ["hlink"] = Color(scheme[6]), ["folHlink"] = Color(scheme[7])
                });
                var title = GetTextDefault(0, 0, master, scheme);
                var body = GetTextDefault(1, 0, master, scheme);
                themes.Add(new(themeId, master.Name, colors, title.Font.LatinFont, body.Font.LatinFont, title.Font.EastAsianFont, body.Font.EastAsianFont));
                masters.Add(new SlideMasterDesign(master.Id, master.Name, themeId, [], new(master.Background))
                {
                    Artwork = master.Artwork, TitleStyle = Formatting(title), BodyStyle = Formatting(body)
                });
                layouts.Add(new(master.LayoutId, master.Name, master.Id, []));
            }
            return new(themes.MoveToImmutable(), masters.MoveToImmutable(), layouts.MoveToImmutable());

            static SlidePlaceholderFormatting Formatting(TextDefaults item) => new(PointSize: item.Font.PointSize, Bold: item.Font.Bold,
                Alignment: item.Paragraph.Alignment, TextColor: item.Font.Color is { } color ? new SlidePaint(color) : null,
                LatinFont: item.Font.LatinFont, EastAsianFont: item.Font.EastAsianFont);
        }

        private string ReadSpeakerNotes(uint notesId, uint slideId, string location)
        {
            if (notesId == 0) return "";
            if (!_notes.TryGetValue(notesId, out var source))
            {
                Loss("PPT-BINARY-NOTES", location, "演讲者备注引用缺失。");
                return "";
            }
            var note = Resolve(source.PersistId, NotesContainer);
            if (note.Child(1009).UInt32(0) != slideId)
                throw PptRecord.Invalid("演讲者备注所属页面");
            var outline = ReadOutline(source.Text);
            var ctx = new DrawingContext(location, Scheme(note), outline, null);
            var notes = ImmutableArray.CreateBuilder<string>();
            var group = note.Child(Drawing).Child(ArtPage).Child(ArtGroup);
            foreach (var shape in DrawingShapes(group))
            {
                _token.ThrowIfCancellationRequested();
                var text = ShapeText(shape, ctx);
                if (text is { Kind: 2, Text.Length: > 0 }) notes.Add(CleanText(text.Text));
            }
            for (int index = 0; index < outline.Length; index++)
                if (!ctx.UsedOutline.Contains(index) && outline[index] is { Kind: 2, Text.Length: > 0 } text)
                    notes.Add(CleanText(text.Text));
            if (notes.Sum(value => (long)value.Length + 1) > 100_001) throw PptRecord.Invalid("演讲者备注容量");
            return string.Join('\n', notes);
        }

        private SlideTransition? ReadTransition(PptRecord info, string location)
        {
            if (info.Type == 0) return null;
            ushort flags = info.UInt16(10);
            if ((flags & 0x0150) != 0)
                Loss("PPT-BINARY-MEDIA", location, "旧版 PPT 转场的声音及播放控制仅随原件保留。");
            byte type = info.Byte(9), direction = info.Byte(8);
            var effect = type switch
            {
                0 => direction == 1 ? SlideTransitionKind.FadeThroughBlack : SlideTransitionKind.Cut,
                6 or 23 => SlideTransitionKind.Fade,
                10 when direction < 4 => SlideTransitionKind.Wipe,
                20 when direction < 4 => SlideTransitionKind.Push,
                _ => (SlideTransitionKind?)null
            };
            if (effect is null)
                Loss("PPT-BINARY-TRANSITION", location, "当前编辑器无法等价重现旧版 PPT 的此种幻灯片切换。");
            var motion = effect is SlideTransitionKind.Wipe or SlideTransitionKind.Push ? direction switch
            {
                1 => SlideTransitionDirection.Up, 2 => SlideTransitionDirection.Right, 3 => SlideTransitionDirection.Down,
                _ => SlideTransitionDirection.Left
            } : SlideTransitionDirection.Left;
            bool manual = (flags & 1) != 0;
            uint? advance = (flags & 0x0400) != 0 ? (uint)Math.Clamp(info.Int32(0), 0, 86_399_000) : null;
            var kind = effect ?? SlideTransitionKind.Cut;
            uint duration = kind == SlideTransitionKind.Cut ? 0u : info.Byte(12) switch { 1 => 500u, 2 => 250u, _ => 750u };
            return kind == SlideTransitionKind.Cut && manual && advance is null ? null : new(kind, duration, motion, manual, advance);
        }

        private static bool HasUnsupportedAnimation(PptRecord page)
        {
            var tags = page.Child(5000).Children.Where(item => item.Type == 5002);
            if (tags.Where(tag => tag.Child(CString) is { Data.Length: 16 } name && Unicode(name.Data) == "___PPT10")
                .SelectMany(tag => tag.Child(5003).Children).Any(item => item.Type is 0xf144 or 0x2b02))
                return true;
            var group = page.Child(Drawing).Child(ArtPage).Child(ArtGroup);
            return DrawingShapes(group).Any(shape => shape.Child(ArtClientData).Children.Any(node => node.Type is 4081 or 4116));
        }
    }

    private static IEnumerable<PptRecord> DrawingShapes(PptRecord group, int depth = 0)
    {
        if (depth > SlideObjectTree.MaximumDepth) yield break;
        foreach (var node in group.Children)
        {
            if (node.Type == ArtShape) yield return node;
            if (node.Type != ArtGroup) continue;
            foreach (var member in DrawingShapes(node, depth + 1)) yield return member;
        }
    }
}
