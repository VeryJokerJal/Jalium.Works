using System.Diagnostics.CodeAnalysis;
using System.Xml;

namespace Jalium.Works.Visio;

public static partial class VisioSdk
{
    public static void Validate(DiagramDocument document, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        token.ThrowIfCancellationRequested();
        var ids = new HashSet<Guid>();
        Check(document.Format == 1 && document.Revision >= 0, "不支持的图示版本或修订号。");
        Id(document.Id);
        Name(document.Name);
        Check(!document.Masters.IsDefault && document.Masters.Length is >= 1 and <= 512, "母形状数量应为 1 到 512 个。");
        Check(!document.Pages.IsDefault && document.Pages.Length is >= 1 and <= 128, "图示应包含 1 到 128 页。");
        var masters = new Dictionary<Guid, DiagramMaster>();
        var names = Names();
        foreach (var master in document.Masters)
        {
            Check(master is not null && Enum.IsDefined(master.Symbol), "母形状类型无效。");
            Id(master.Id);
            Name(master.Name);
            Name(master.Stencil);
            Check(names.Add(master.Stencil + "\0" + master.Name), "模具中的母形状名称重复。");
            Size(master.Width, master.Height);
            Check(Color(master.Fill) && Color(master.Ink) && Color(master.Stroke), "母形状颜色无效。");
            masters.Add(master.Id, master);
        }
        names.Clear();
        long total = 0, text = 0, cells = 0, formulas = 0, comments = 0;
        foreach (var page in document.Pages)
        {
            token.ThrowIfCancellationRequested();
            Check(page is not null && page.Width is >= 72 and <= 14400 && page.Height is >= 72 and <= 14400 &&
                page.Scale is >= .001 and <= 100000, "页幅或比例尺无效。");
            Id(page.Id);
            Name(page.Name);
            Check(names.Add(page.Name), "页面名称重复。");
            Check(page.Paper is { Width: >= 72 and <= 14400, Height: >= 72 and <= 14400, Margin: >= 0 } paper &&
                paper.Margin * 2 < Math.Min(paper.Width, paper.Height), "打印纸张或页边距无效。");
            Check(!page.Layers.IsDefault && page.Layers.Length is >= 1 and <= 128 && !page.Shapes.IsDefault &&
                !page.Connectors.IsDefault && page.Shapes.Length <= 2048 && page.Connectors.Length <= 4096 &&
                (total += page.Shapes.Length + page.Connectors.Length) <= 16000, "图层、形状或连线超出容量。");
            var layerNames = Names();
            var layers = new HashSet<Guid>();
            foreach (var layer in page.Layers)
            {
                Check(layer is not null, "图层不能为空。");
                Id(layer.Id);
                Name(layer.Name);
                Check(layerNames.Add(layer.Name), "同一页的图层名称不能重复。");
                layers.Add(layer.Id);
            }
            Check(page.LastSheetId >= 0, "图示形状编号无效。");
            var numbers = new HashSet<int>();
            var shapes = new HashSet<Guid>();
            foreach (var shape in page.Shapes)
            {
                token.ThrowIfCancellationRequested();
                Check(shape is not null && layers.Contains(shape.LayerId), "找不到形状所属的图层。");
                Id(shape.Id);
                shapes.Add(shape.Id);
                Check(shape.SheetId >= 0 && (shape.SheetId == 0 || numbers.Add(shape.SheetId)), "图示形状编号重复或无效。");
                if (shape.WidthFormula is { } widthFormula) Formula(widthFormula);
                if (shape.HeightFormula is { } heightFormula) Formula(heightFormula);
                Check(masters.TryGetValue(shape.MasterId, out var master), "找不到引用的母形状。");
                var b = Resolve(shape, master).Bounds;
                Size(b.Width, b.Height);
                Check(b.X >= 0 && b.Y >= 0 && b.Right <= page.Width && b.Bottom <= page.Height, "形状超出页面边界。");
                Check((shape.Fill is null || Color(shape.Fill)) && (shape.Ink is null || Color(shape.Ink)) &&
                    (shape.Stroke is null || Color(shape.Stroke)), "形状颜色应使用 #RRGGBB。");
                Value(shape.Label, 2048);
                Check(!shape.Fields.IsDefault && shape.Fields.Length <= 64 && (cells += shape.Fields.Length) <= 65536,
                    "形状数据字段过多。");
                Check(shape.SourceFormulas.Length <= 512, "形状的原始公式数量超出限制。");
                foreach (var source in shape.SourceFormulas)
                {
                    Check(source is not null, "原始形状公式无效。");
                    Name(source.Cell);
                    Value(source.Expression, 4096);
                    Value(source.CachedValue, 4096);
                }
                if (shape.Indicator is { } rule)
                {
                    Name(rule.Field);
                    Check(double.IsFinite(rule.Low) && double.IsFinite(rule.High) && rule.Low < rule.High,
                        "数据图形需要两个递增的数值阈值。");
                }
                if (shape.Fields.IsEmpty) continue;
                var fields = Names();
                foreach (var field in shape.Fields)
                {
                    Check(field is not null && fields.Add(field.Name), "形状数据字段名称重复。");
                    Name(field.Name);
                    Value(field.Value, 2048);
                    if (field.Formula is { } formula) Formula(formula);
                    if (field.Link is { } link)
                    {
                        Check(field.Formula is null && Enum.IsDefined(link.Status) && link.RefreshedUtc.Offset == TimeSpan.Zero &&
                            link.RefreshedUtc > DateTimeOffset.MinValue, "字段的外部数据关联无效。");
                        DiagramTable.ValidateSource(link.Source);
                        DiagramTable.ValidateName(link.KeyColumn);
                        DiagramTable.ValidateName(link.ValueColumn);
                        DiagramTable.ValidateKey(link.Key);
                        Check((text += link.Source.Length + link.KeyColumn.Length + link.ValueColumn.Length + link.Key.Length) <= 2_000_000,
                            "图示数据关联超出容量。");
                    }
                }
            }
            foreach (var edge in page.Connectors)
            {
                token.ThrowIfCancellationRequested();
                Check(edge is not null && layers.Contains(edge.LayerId) && Color(edge.Stroke), "连线的图层或颜色无效。");
                Id(edge.Id);
                Value(edge.Label, 256);
                Check(Endpoint(edge.From) && Endpoint(edge.To) && edge.From.ShapeId != edge.To.ShapeId,
                    "请连接同一页内两个不同的形状。");
                Check(!edge.Waypoints.IsDefault && edge.Waypoints.Length <= 32 &&
                    edge.Waypoints.All(point => point.X >= 0 && point.X <= page.Width && point.Y >= 0 && point.Y <= page.Height),
                    "连线控制点无效。");
            }
            Check(page.Comments.Length <= 2048 && (comments += page.Comments.Length) <= 10000, "评审批注过多。");
            if (!page.Comments.IsEmpty)
            {
                var targets = page.Connectors.Select(edge => edge.Id).Concat(shapes).Append(page.Id).ToHashSet();
                var roots = new Dictionary<Guid, Guid>();
                foreach (var item in page.Comments)
                {
                    Check(item is not null && targets.Contains(item.TargetId), "批注的定位对象不存在。");
                    Id(item.Id);
                    Name(item.Author);
                    Check(!string.IsNullOrWhiteSpace(item.Text) && item.CreatedUtc.Offset == TimeSpan.Zero &&
                        item.CreatedUtc > DateTimeOffset.MinValue, "批注内容或时间无效。");
                    Value(item.Text, 4096);
                    if (item.ReplyTo is null) roots.Add(item.Id, item.TargetId);
                }
                foreach (var reply in page.Comments)
                    if (reply.ReplyTo is { } parent)
                        Check(!reply.Resolved && roots.TryGetValue(parent, out var target) && target == reply.TargetId,
                            "回复需要指向同一对象上的主批注。");
            }
            bool Endpoint(DiagramEndpoint? end) => end is not null && shapes.Contains(end.ShapeId) && Enum.IsDefined(end.Port);
        }

        static HashSet<string> Names() => new(StringComparer.OrdinalIgnoreCase);
        void Id(Guid id) => Check(id != Guid.Empty && ids.Add(id), "图示中的标识为空或重复。");
        void Formula(string value)
        {
            Check(++formulas <= 16384, "图示中的公式数量超出限制。");
            Value(value, 512);
        }
        void Value(string value, int limit)
        {
            Check(value is not null && value.Length <= limit && (text += value.Length) <= 2_000_000, "图示文字超出容量。");
            XmlText(value);
        }
        static void Name(string value)
        {
            Check(!string.IsNullOrWhiteSpace(value) && value.Length <= 128 && value.Trim() == value && !value.Any(char.IsControl),
                "请输入不超过 128 个字符且没有前后空格的名称。");
            XmlText(value);
        }
        static void XmlText(string value)
        {
            try { XmlConvert.VerifyXmlChars(value); }
            catch (XmlException ex) { throw new InvalidDataException("图示文字包含无效字符。", ex); }
        }
        static void Size(double width, double height) =>
            Check(width is >= 12 and <= 14400 && height is >= 12 and <= 14400, "形状尺寸无效。");
        static bool Color(string value) => value is { Length: 7 } && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789ABCDEFabcdef") < 0;
        static void Check([DoesNotReturnIf(false)] bool valid, string message)
        {
            if (!valid) throw new InvalidDataException(message);
        }
    }

    public static DiagramFigure Resolve(DiagramShape shape, DiagramMaster master)
    {
        if (shape.MasterId != master.Id) throw new ArgumentException("母形状标识不匹配。", nameof(master));
        return new(shape, master, new(shape.X, shape.Y, shape.Width ?? master.Width, shape.Height ?? master.Height),
            shape.Fill ?? master.Fill, shape.Stroke ?? master.Stroke, shape.Ink ?? master.Ink);
    }

    internal static void CheckLocks(DiagramDocument before, DiagramDocument after)
    {
        var pages = after.Pages.ToDictionary(item => item.Id);
        var currentMasters = before.Masters.ToDictionary(item => item.Id);
        var nextMasters = after.Masters.ToDictionary(item => item.Id);
        foreach (var page in before.Pages)
        {
            var locked = page.Layers.Where(layer => layer.Locked).Select(layer => layer.Id).ToHashSet();
            if (locked.Count == 0) continue;
            if (!pages.TryGetValue(page.Id, out var next) || !locked.IsSubsetOf(next.Layers.Select(layer => layer.Id)) ||
                !page.Connectors.Where(edge => locked.Contains(edge.LayerId)).SequenceEqual(next.Connectors.Where(edge => locked.Contains(edge.LayerId))) ||
                !page.Shapes.Where(shape => locked.Contains(shape.LayerId)).SequenceEqual(next.Shapes.Where(shape => locked.Contains(shape.LayerId))))
                throw new InvalidOperationException("此操作会改动锁定图层，请先解锁。");
            foreach (var shape in page.Shapes.Where(item => locked.Contains(item.LayerId)))
            {
                var old = Resolve(shape, currentMasters[shape.MasterId]);
                var updated = Resolve(shape, nextMasters[shape.MasterId]);
                if (old.Master.Symbol != updated.Master.Symbol || old with { Master = updated.Master } != updated)
                    throw new InvalidOperationException("更改母形状会影响锁定图层的实例。");
            }
        }
    }
}
