using Jalium.Works.Engine;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader
{
    private readonly Dictionary<int, int[]> _children = [];
    private readonly Dictionary<int, LogicalBounds> _grids = [];
    private readonly Dictionary<int, LogicalBounds> _local = [];
    private readonly HashSet<int> _expanded = [];

    private static LogicalBounds? GroupBox(PptRecord record, bool line = false)
    {
        int x = record.Int32(0), y = record.Int32(4);
        double width = (double)record.Int32(8) - x, height = (double)record.Int32(12) - y;
        if (line)
        {
            if (width == 0 && height > 0) width = 1;
            if (height == 0 && width > 0) height = 1;
        }
        return width > 0 && height > 0 ? new(x, y, width, height) : null;
    }

    private SourcePage Expand(SourcePage page, Dictionary<int, SourceObject> entries, int? number)
    {
        var placed = new List<int>();
        foreach (int id in page.Objects)
        {
            if (!entries.TryGetValue(id, out var source) || source.Parent != page.Id)
            {
                placed.Add(id);
                continue;
            }
            Place(id, 0);
        }
        if (placed.Count > MaxObjects || placed.Distinct().Count() != placed.Count) throw Bad();
        return page with { Objects = [.. placed] };

        void Place(int id, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth >= 12 || !_children.TryGetValue(id, out var members) || members.Length == 0 ||
                !_shapes.TryGetValue(id, out var group) || group is not { Hidden: false, Rotation: 0, Box: { } box } ||
                !_grids.TryGetValue(id, out var grid))
            {
                placed.Add(id);
                return;
            }
            if (!_expanded.Add(id)) throw Bad();
            Loss("PUB-GROUP", $"组合 {id}", "按组合内坐标拆为独立对象，不保留组合关系。", number);
            foreach (int child in members)
            {
                if (!entries.TryGetValue(child, out var entry) || entry.Parent != id ||
                    !_shapes.TryGetValue(child, out var art) || !_local.TryGetValue(child, out var local))
                {
                    Loss("PUB-CHILD", $"组合 {id} · 子项 {child}", "缺少可核对的位置或父子关系，未展开。", number);
                    continue;
                }
                double x = box.X + (local.X - grid.X) * box.Width / grid.Width;
                double y = box.Y + (local.Y - grid.Y) * box.Height / grid.Height;
                double w = local.Width * box.Width / grid.Width, h = local.Height * box.Height / grid.Height;
                if (art.Kind == 20)
                {
                    w = Math.Max(w, .01);
                    h = Math.Max(h, .01);
                }
                // A horizontal or vertical rule may lie exactly on a group edge.
                double tolerance = art.Kind == 20 ? .02 : 0;
                if (w is < .01 or > 7200 || h is < .01 or > 7200 ||
                    x >= box.X + box.Width + tolerance || y >= box.Y + box.Height + tolerance ||
                    x + w <= box.X - tolerance || y + h <= box.Y - tolerance)
                {
                    Loss("PUB-CHILD", $"组合 {id} · 子项 {child}", "子项位于可还原范围之外。", number);
                    continue;
                }
                _shapes[child] = art with { Box = new(x, y, w, h) };
                entries[child] = entry with { Parent = page.Id };
                Place(child, depth + 1);
            }
        }
    }
}
