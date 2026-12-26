using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Visio;

internal sealed partial class VisioPackageImport
{
    private DiagramPage ReadPage(XElement definition, XElement content)
    {
        string pageName = Unique(NameOf(definition), $"绘图页 {pageNames.Count + 1}", pageNames);
        var sheet = definition.Element(V + "PageSheet");
        double width = 72 * Number(sheet, "PageWidth", 8.5);
        double height = 72 * Number(sheet, "PageHeight", 11);
        double scale = Number(sheet, "DrawingScale", 1) / Number(sheet, "PageScale", 1);
        if (width is not (>= 72 and <= 14400) || height is not (>= 72 and <= 14400) || scale is not (>= .001 and <= 100000))
            throw new InvalidDataException("绘图纸张或比例无效。");
        if (definition.Attribute("BackPage") is not null || (string?)definition.Attribute("Background") == "1")
            Warn(pageName, "BACKGROUND", "背景页将独立导入，页面叠放关系不迁移。");
        var layers = new List<DiagramLayer> { new(Guid.NewGuid(), "默认图层") };
        var indices = new Dictionary<int, DiagramLayer>();
        var layerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { layers[0].Name };
        foreach (var section in sheet?.Elements(V + "Section").Where(s => (string?)s.Attribute("N") == "Layer") ?? [])
        {
            foreach (var row in section.Elements(V + "Row"))
            {
                int ix = Id(row, "IX");
                var name = Unique(Value(row, "Name") ?? Value(row, "NameUniv"), $"图层 {ix + 1}", layerNames);
                var layer = new DiagramLayer(Guid.NewGuid(), name, Number(row, "Visible", 1) != 0,
                    Number(row, "Lock", 0) != 0, Number(row, "Print", 1) != 0);
                if (layers.Count >= 128 || !indices.TryAdd(ix, layer)) throw new InvalidDataException("图层无效。");
                layers.Add(layer);
            }
        }
        var shapes = content.Element(V + "Shapes")?.Elements(V + "Shape")
            .Where(element => (string?)element.Attribute("Del") != "1").Take(6145).ToArray() ?? [];
        if (shapes.Length > 6144 || (objects += shapes.Length) > 16000) throw new InvalidDataException("图示对象过多。");
        var byNumber = new Dictionary<int, XElement>();
        foreach (var s in shapes)
            if (!byNumber.TryAdd(Id(s), s)) throw new InvalidDataException("同一页面内的形状编号重复。");
        var connections = content.Element(V + "Connects")?.Elements(V + "Connect").Take(16385).ToArray() ?? [];
        if (connections.Length > 16384) throw new InvalidDataException("图示连接记录过多。");
        var references = connections.Where(c => (string?)c.Attribute("FromCell") is "BeginX" or "EndX")
            .ToLookup(c => Id(c, "FromSheet"));
        if (references.Any(group => !byNumber.ContainsKey(group.Key)) || references.Sum(group => group.Count()) != connections.Length)
            Warn(pageName, "GLUE", "无法将部分附着关系转换为两端胶合的连接线。");

        var items = new Dictionary<int, DiagramShape>();
        var edges = new List<(int Id, XElement Shape, Guid Layer)>();
        var connectors = ImmutableArray.CreateBuilder<DiagramConnector>();
        int last = byNumber.Keys.DefaultIfEmpty().Max();
        foreach (var (number, element) in byNumber)
        {
            token.ThrowIfCancellationRequested();
            string location = $"{pageName} · Sheet.{number}";
            SourceMaster? source = null;
            if (element.Attribute("Master") is not null && !masterIndex.TryGetValue(Id(element, "Master"), out source))
                Warn(location, "MASTER_MISSING", "缺少引用的母形状，已改用基本形状。");
            var membership = Value(element, "LayerMember") ?? Value(source?.Source, "LayerMember");
            var layer = LayerOf(membership, location);
            if (references.Contains(number) || Cell(element, "BeginX") is not null ||
                Cell(source?.Source, "BeginX") is not null || (string?)element.Attribute("OneD") == "1")
            {
                edges.Add((number, element, layer.Id));
                continue;
            }
            if (items.Count >= 2048) throw new InvalidDataException("图示形状过多。");
            var master = source?.Template ?? Infer(NameOf(element), element);
            var w = 72 * Number(element, "Width", master.Width / 72);
            var h = 72 * Number(element, "Height", master.Height / 72);
            if (Cell(element, "PinX") is null || Cell(element, "PinY") is null)
                Warn(location, "POSITION", "缺少定位值，已将形状居中。");
            double anchorX = Number(element, "PinX", width / 144) * 72;
            double anchorY = Number(element, "PinY", height / 144) * 72;
            double localX = Number(element, "LocPinX", Number(source?.Source, "LocPinX", master.Width / 144) * w / master.Width) * 72;
            double localY = Number(element, "LocPinY", Number(source?.Source, "LocPinY", master.Height / 144) * h / master.Height) * 72;
            double x = anchorX - localX;
            double y = height - anchorY - h + localY;
            if (!double.IsFinite(x) || !double.IsFinite(y)) throw new InvalidDataException("形状坐标无效。");
            if (w < 12 || h < 12 || w > width || h > height || x < -.01 || y < -.01 || x + w > width + .01 || y + h > height + .01)
                Warn(location, "BOUNDS", "原尺寸或位置超出支持范围，已缩放或移入绘图页。");
            w = Math.Clamp(w, 12, width);
            h = Math.Clamp(h, 12, height);
            if (Number(element, "Angle", 0) != 0 || Number(element, "FlipX", 0) != 0 || Number(element, "FlipY", 0) != 0)
                Warn(location, "ROTATION", "旋转和翻转未迁移。");
            if (element.Element(V + "Shapes") is not null || element.Element(V + "ForeignData") is not null)
                Warn(location, "GROUP", "组合或嵌入对象按外框和顶层文字转换。");
            var label = TextOf(element, source?.Source, location, 2048);
            var data = ReadFields(element, location);
            var item = new DiagramShape(Guid.NewGuid(), layer.Id, master.Id, Math.Clamp(x, 0, width - w),
                Math.Clamp(y, 0, height - h), label)
            {
                SheetId = number > 0 ? number : checked(++last),
                Width = Cell(element, "Width") is null && w == master.Width ? null : w,
                Height = Cell(element, "Height") is null && h == master.Height ? null : h,
                Fill = Color(element, "FillForegnd"), Stroke = Color(element, "LineColor"),
                Fields = data, SourceFormulas = ArchiveExpressions(element, location)
            };
            items.Add(number, item);
        }
        if (edges.Count > 4096) throw new InvalidDataException("图示连线过多。");
        foreach (var (number, edge, layer) in edges)
        {
            token.ThrowIfCancellationRequested();
            string location = $"{pageName} · Sheet.{number}";
            var ends = references[number];
            var start = Endpoint("BeginX");
            var finish = Endpoint("EndX");
            if (start is null || finish is null || start.Id == finish.Id)
            {
                Warn(location, "CONNECTOR", "连线的两端未连接到不同的顶层形状，已省略。");
                continue;
            }
            connectors.Add(new(Guid.NewGuid(), layer, new(start.Id), new(finish.Id), TextOf(edge, null, location, 256))
            {
                Stroke = Color(edge, "LineColor") ?? "#65798D",
                Arrow = Number(edge, "EndArrow", 1) > 0
            });

            DiagramShape? Endpoint(string attribute)
            {
                var to = ends.Where(c => (string?)c.Attribute("FromCell") == attribute).Select(c => Id(c, "ToSheet"))
                    .Distinct().Take(2).ToArray();
                return to.Length == 1 ? items.GetValueOrDefault(to[0]) : null;
            }
        }
        if (connectors.Count > 0) Warn(pageName, "ROUTING", "已保留起点、终点和连线文字，端口、折点和跳线将重新计算。");
        return new(Guid.NewGuid(), pageName, width, height, [.. layers], [.. items.Values], connectors.ToImmutable())
        {
            LastSheetId = last, Scale = scale, Paper = new(width, height, 0)
        };

        DiagramLayer LayerOf(string? membership, string location)
        {
            if (string.IsNullOrWhiteSpace(membership)) return layers[0];
            var numbers = membership.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (numbers.Length == 0) return layers[0];
            var assigned = new List<DiagramLayer>();
            foreach (var value in numbers)
            {
                if (!int.TryParse(value, NumberStyles.None, Invariant, out int index) || !indices.TryGetValue(index, out var layer))
                    throw new InvalidDataException("形状引用了未知图层。");
                assigned.Add(layer);
            }
            if (assigned.Count == 1) return assigned[0];
            Warn(location, "LAYERS", "多图层成员已合并，保留最严格的可见、锁定和打印设置。");
            bool show = assigned.All(l => l.Visible), locked = assigned.Any(l => l.Locked), print = assigned.All(l => l.Printable);
            var subset = assigned.FirstOrDefault(l => l.Visible == show && l.Locked == locked && l.Printable == print);
            if (subset is not null) return subset;
            var existing = layers.FirstOrDefault(l => l.Name.StartsWith("合并图层", StringComparison.Ordinal) &&
                l.Visible == show && l.Locked == locked && l.Printable == print);
            if (existing is not null) return existing;
            if (layers.Count >= 128) throw new InvalidDataException("图层数量超出限制。");
            var combined = new DiagramLayer(Guid.NewGuid(), Unique("合并图层", "图层", layerNames), show, locked, print);
            layers.Add(combined);
            return combined;
        }
    }

    private string TextOf(XElement shape, XElement? master, string location, int max)
    {
        var text = (shape.Element(V + "Text") ?? master?.Element(V + "Text"))?.Value.TrimEnd('\n', '\r') ?? "";
        if (text.Length <= max) return text;
        Warn(location, "TEXT", "过长的显示文字已截短。");
        return text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    }

    private ImmutableArray<DiagramField> ReadFields(XElement shape, string location)
    {
        var fields = ImmutableArray.CreateBuilder<DiagramField>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in shape.Elements(V + "Section").Where(s => (string?)s.Attribute("N") == "Property"))
        {
            foreach (var row in section.Elements(V + "Row"))
            {
                if ((string?)row.Attribute("Del") == "1") continue;
                string name = Unique((string?)row.Attribute("N") ?? Value(row, "Label"), $"字段 {fields.Count + 1}", names);
                string value = Value(row, "Value") ?? "";
                if (value.Length > 2048 || fields.Count >= 64)
                {
                    Warn(location, "DATA", "已跳过超过字段或长度限制的形状数据。");
                    break;
                }
                fields.Add(new(name, value));
            }
        }
        return fields.ToImmutable();
    }

    private ImmutableArray<DiagramSourceFormula> ArchiveExpressions(XElement source, string location)
    {
        var list = ImmutableArray.CreateBuilder<DiagramSourceFormula>();
        foreach (var cell in source.Descendants(V + "Cell"))
        {
            token.ThrowIfCancellationRequested();
            var raw = (string?)cell.Attribute("F");
            if (string.IsNullOrWhiteSpace(raw) || raw is "Inh" or "No Formula") continue;
            string name = (string?)cell.Attribute("N") ?? "Cell";
            if (cell.Parent?.Name == V + "Row")
            {
                var row = cell.Parent;
                name = $"{(string?)row.Parent?.Attribute("N")}.{(string?)row.Attribute("N") ?? (string?)row.Attribute("IX")}.{name}";
            }
            string value = (string?)cell.Attribute("V") ?? "";
            if (list.Count == 512 || raw.Length > 4096 || value.Length > 4096 || name.Length > 128 || name.Any(char.IsControl))
            {
                Warn(location, "EXPRESSION_LIMIT", "部分原始公式超出保留范围，完整表达式仍在源文件。");
                break;
            }
            list.Add(new(name, raw, value));
            retainedExpressions++;
        }
        return list.ToImmutable();
    }
}
