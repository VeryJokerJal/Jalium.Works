using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader
{
    private PresentationDocument? BuildCopy()
    {
        var slides = new List<Slide>();
        var assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        var vectors = ImmutableDictionary.CreateBuilder<Guid, SlideVisualAsset>();
        var triangles = new Dictionary<(string Fill, bool Flip), ArtAsset>();
        var consumed = new HashSet<int>();
        var masters = new HashSet<int>();
        var mentioned = new HashSet<int>(_expanded);
        var appendix = new List<(int Id, string Text)>();
        double width = _layout?.Width ?? 210 * 72 / 25.4;
        double height = _layout?.Height ?? 297 * 72 / 25.4;
        using var inspector = new DocumentOutput.SlideTextInspector(token);
        int budget = 0, objectCount = 0, work = 0;
        if (_layout is { } layout)
        {
            var links = PlanLinks(layout, Overflows);
            foreach (var page in layout.Pages)
            {
                token.ThrowIfCancellationRequested();
                int number = slides.Count + 1;
                var items = new List<SlideObject>();
                if (page.MasterId is int masterId)
                {
                    if (layout.Masters.TryGetValue(masterId, out var master))
                    {
                        if (masters.Add(masterId) && master.Objects.Length != 0)
                            Loss("PUB-MASTER", $"母版 {masterId}", "母版对象已转为独立的页面对象。", number);
                        Place(master, true);
                    }
                    else Loss("PUB-NO-MASTER", $"母版 {masterId}", "未找到母版。", number);
                }
                Place(page, false);
                slides.Add(MakeSlide(items));

                void Place(SourcePage source, bool isMaster)
                {
                    foreach (int id in source.Objects)
                    {
                        token.ThrowIfCancellationRequested();
                        if (++objectCount > 10_000 || items.Count >= SlideObjectTree.MaximumObjects) throw Bad();
                        mentioned.Add(id);
                        string label = $"对象 {id}";
                        if (!layout.Objects.TryGetValue(id, out var entry) || entry.Parent != source.Id ||
                            !_shapes.TryGetValue(id, out var art))
                        {
                            Loss("PUB-OBJECT", label, "未找到与页面一致的绘图记录。", number);
                            continue;
                        }
                        if (art.Hidden)
                        {
                            Loss("PUB-HIDDEN", label, "隐藏或删除的对象已排除。", number);
                            continue;
                        }
                        if (entry.Kind == 0x10 && art is { Box: { } outer, Rotation: 0 } &&
                            MakeTable(id, outer, Overflows) is { } grid && (isMaster || !consumed.Contains(grid.Story)))
                        {
                            consumed.Add(grid.Story);
                            items.Add(new(Guid.NewGuid(), SlideObjectKind.Table, outer) { Name = label, Table = grid.Table });
                            Loss("PUB-TABLE", label,
                                $"重建 {grid.Table.RowCount} 行、{grid.Table.ColumnCount} 列，请核对字号、边线与合并范围。", number);
                            if (grid.Overflow) Loss("PUB-CELL-FIT", label,
                                "部分单元格文字可能被裁切。可编辑副本保留完整内容，请调整行高后再打印。", number);
                            continue;
                        }
                        if (entry.Kind is not (1 or 0x20))
                        {
                            var preview = art.Box is null ? null : Picture(art.Picture)?.Raster;
                            _issues.Add(new(PublicationImportSeverity.Loss, "PUB-UNSUPPORTED", label,
                                $"未转换类型 0x{entry.Kind:X2} 的组合、表格或特殊对象。" +
                                (preview is null ? "" : "内嵌图仅供核对，不会写入副本。"), number) { Preview = preview });
                            continue;
                        }
                        if (art.Box is not { } box)
                        {
                            Loss("PUB-ANCHOR", label, "缺少可用的位置或对象在页面外。", number);
                            continue;
                        }
                        if (entry.Story is int story)
                        {
                            if (!_stories.TryGetValue(story, out var text))
                            {
                                Loss("PUB-NO-STORY", label, $"无法读取正文 {story}。", number);
                                continue;
                            }
                            if (!isMaster && links.TryGetValue(id, out var linked))
                            {
                                consumed.Add(story);
                                if (items.Count + linked.Count > SlideObjectTree.MaximumObjects) throw Bad();
                                items.AddRange(linked);
                                Loss("PUB-COLUMNS", label, $"正文 {story} 按原框链重新续排，副本中的各栏可独立编辑。", number);
                                continue;
                            }
                            if (!isMaster && !consumed.Add(story))
                            {
                                Loss("PUB-LINK", label, $"链接的正文 {story} 只在首框或附页中保留一次。", number);
                                continue;
                            }
                            consumed.Add(story);
                            if (string.IsNullOrWhiteSpace(text)) continue;
                            string sourceText = text.EndsWith('\n') ? text[..^1] : text;
                            if ((work += text.Length) > 1_048_576) throw Bad();
                            var areas = art.Rotation == 0 ? TextAreas(source, id, box) : [box];
                            var parts = FitText(label, sourceText, art, box, areas, Overflows);
                            if (parts is not null)
                            {
                                if (items.Count + parts.Count > SlideObjectTree.MaximumObjects) throw Bad();
                                items.AddRange(parts);
                                if (areas.Count > 1 || areas[0] != box)
                                    Loss("PUB-WRAP", label, "正文绕过插图与图注重排，分段文字框可独立编辑。", number);
                                Loss("PUB-TYPE", label, $"正文 {story} 保留纯文本，字号按可用空间重算。请复核字体、段落和字段。", number);
                            }
                            else
                            {
                                if (!appendix.Any(value => value.Id == story)) appendix.Add((story, sourceText));
                                Loss("PUB-REFLOW", label, $"正文 {story} 在原框中放不下，移至末尾附页。", number);
                            }
                        }
                        else if (art.Picture != 0)
                        {
                            if (Picture(art.Picture) is not { } asset)
                            {
                                Loss("PUB-IMAGE", label, $"插图 {art.Picture} 缺失、超限或格式不受支持。", number);
                                continue;
                            }
                            assets[asset.Raster.Id] = asset.Raster;
                            if (asset.Vector is { } vector) vectors[vector.Id] = vector;
                            items.Add(new(Guid.NewGuid(), SlideObjectKind.Image, box, Rotation: art.Rotation,
                                AssetId: asset.Raster.Id, AlternateText: $"原插图 {art.Picture}")
                            {
                                Name = label,
                                Visual = asset.Vector is { } v ? new(SlideVisualKind.Svg, v.Id) : null
                            });
                            Loss("PUB-PICTURE", label, (asset.Vector is null ? "图片" : "矢量插图转为 SVG，") +
                                "已按原框放置，请检查裁剪、颜色与效果。", number);
                        }
                        else if (art.Kind == 20 && art.Stroke is { } ink &&
                            (box.Width <= .02 || box.Height <= .02))
                        {
                            var rule = box.Width <= .02 ? box with { X = box.X - art.Thickness / 2, Width = art.Thickness } :
                                box with { Y = box.Y - art.Thickness / 2, Height = art.Thickness };
                            items.Add(new(Guid.NewGuid(), SlideObjectKind.Rectangle, rule, Fill: ink, Rotation: art.Rotation)
                                { Name = label, IsDecorative = true });
                            Loss("PUB-RULE", label, "直线转为同宽的实色分隔条。", number);
                        }
                        else if (art.Kind == 6 && art.Fill is { } tint && triangles.Count < 64)
                        {
                            var key = (tint, art.FlipVertical);
                            if (!triangles.TryGetValue(key, out var triangle))
                            {
                                string points = art.FlipVertical ? "0,0 100,0 50,100" : "50,0 100,100 0,100";
                                string svg = $"<svg xmlns='http://www.w3.org/2000/svg' width='64' height='64' viewBox='0 0 100 100' preserveAspectRatio='none'><polygon fill='{tint}' points='{points}'/></svg>";
                                var vector = SlideVisualAsset.ReadSvg(System.Text.Encoding.UTF8.GetBytes(svg));
                                var thumbnail = DocumentOutput.CreateSvgPreview(SlideSvgDrawing.Read(vector.Bytes.AsSpan())) ?? throw Bad();
                                triangle = new(thumbnail, vector);
                                triangles.Add(key, triangle);
                            }
                            vectors[triangle.Vector!.Id] = triangle.Vector;
                            assets[triangle.Raster.Id] = triangle.Raster;
                            items.Add(new(Guid.NewGuid(), SlideObjectKind.Image, box, Rotation: art.Rotation, AssetId: triangle.Raster.Id)
                            {
                                Name = label, IsDecorative = true, Visual = new(SlideVisualKind.Svg, triangle.Vector.Id)
                            });
                            Loss("PUB-TRIANGLE", label, "按外框近似为等腰三角形，原有控制点不再联动。", number);
                        }
                        else if (art.Kind is 1 or 3 && (art.Fill is not null || art.Stroke is not null))
                        {
                            items.Add(new(Guid.NewGuid(), art.Kind == 1 ? SlideObjectKind.Rectangle : SlideObjectKind.Ellipse,
                                box, Fill: art.Fill, Stroke: art.Stroke, Rotation: art.Rotation) { Name = label, IsDecorative = true });
                            Loss("PUB-FILL", label, "保留可识别的填充与轮廓颜色，线宽与效果可能变化。", number);
                        }
                        else Loss("PUB-DRAWING", label, "无法还原此绘图的几何形状或样式。", number);
                    }
                }
            }
            foreach (var obj in layout.Objects.Values.Where(obj => !mentioned.Contains(obj.Id)))
                Loss("PUB-DETACHED", $"对象 {obj.Id}", "组合子项或未列入输出页，未单独导出。");
            foreach (var story in _stories.Keys.Where(id => !consumed.Contains(id)))
                Loss("PUB-UNASSIGNED", $"正文 {story}", "未能确认其可见页面，已排除。");
        }
        else
        {
            foreach (var story in _stories)
                if (!string.IsNullOrWhiteSpace(story.Value)) appendix.Add((story.Key, story.Value));
            if (appendix.Count != 0)
                Loss("PUB-ORDER", "顺序重排", "仅按文字流顺序恢复，可能包含原先不显示的文字。分享前请核对所有页面。");
        }

        if (appendix.Count != 0) AddTextPages();
        if (slides.All(slide => slide.Objects.IsEmpty)) return null;
        return new(Guid.NewGuid(), [.. slides], width, height)
        {
            Assets = assets.ToImmutable(),
            VisualAssets = vectors.ToImmutable()
        };

        bool Overflows(SlideObject item)
        {
            if ((budget += item.Text.Length + 1) > 12_000_000) throw Bad();
            return inspector.Overflows(item);
        }

        void AddTextPages()
        {
            double inset = Math.Clamp(Math.Min(width, height) * .075, 5, 42);
            double available = width - 2 * inset;
            var lines = new List<SlideObject>();
            using var block = new System.IO.StringWriter();
            var sources = new Queue<(int Id, int Start)>();
            foreach ((int id, string text) in appendix)
            {
                token.ThrowIfCancellationRequested();
                if (block.GetStringBuilder().Length + text.Length + 2 > 16_384) Flush();
                if (sources.Count != 0) block.Write("\n\n");
                sources.Enqueue((id, block.GetStringBuilder().Length));
                block.Write(text);
            }
            Flush();

            void Flush()
            {
                if (sources.Count == 0) return;
                int end = 0;
                string text = block.ToString();
                while (text.Length != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (slides.Count >= MaxPages) throw Bad();
                    var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text,
                        new(inset, inset, available, height - 2 * inset), text, 11, "#1B282B")
                    { Name = $"重排正文 {slides.Count + 1}", TextBox = new(Fit: SlideTextFit.None) };
                    int count = Overflows(shape) ? PublisherSdk.FitPrefix(shape, Overflows) : text.Length;
                    if (count == 0) throw Bad();
                    end += count;
                    while (sources.TryPeek(out var source) && source.Start < end)
                    {
                        Loss("PUB-TEXT", $"正文 {sources.Dequeue().Id}", "纯文本重排，原有字体、链接、段落样式和定位未保留。", slides.Count + 1);
                    }
                    lines.Add(shape with { Text = text[..count] });
                    slides.Add(MakeSlide(lines));
                    text = text[count..];
                    lines.Clear();
                }
                sources.Clear();
                block.GetStringBuilder().Clear();
            }
        }
    }

    private static Slide MakeSlide(List<SlideObject> items) => new(Guid.NewGuid(), "#FFFFFF", [.. items])
    {
        ReadingOrder = [.. items.Where(item => !item.IsDecorative).Select(item => item.Id)]
    };

    private static string Ink(string? fill)
    {
        if (fill is null) return "#162427";
        var rgb = Convert.FromHexString(fill[1..]);
        return .299 * rgb[0] + .587 * rgb[1] + .114 * rgb[2] < 125 ? "#FFFFFF" : "#162427";
    }
}
