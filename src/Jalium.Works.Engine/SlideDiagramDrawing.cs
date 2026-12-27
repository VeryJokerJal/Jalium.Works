using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Produces ordinary, anchored slide shapes shared by the editor, accessible view, print and video paths.</summary>
internal static class SlideDiagramDrawing
{
    private static readonly (string Fill, string Tint, string Ink)[] Palette =
    [
        ("#5145BC", "#EDEAFF", "#372E85"), ("#126E78", "#DCF3F1", "#0E555D"),
        ("#285CB3", "#E5EFFF", "#1F4688"), ("#A14632", "#FFF0E9", "#813927"),
        ("#70439D", "#F3E9FE", "#58347D")
    ];

    internal static SlideObjectGroup Build(Guid id, string name, LogicalBounds frame, SlideDiagram diagram, SlideObjectGroup? previous)
    {
        var definition = diagram.Structure();
        var labels = diagram.Nodes.ToDictionary(n => n.Id, n => n.Text);
        if (previous?.Diagram is { } old && old.Layout == definition.Layout && old.Links.SequenceEqual(definition.Links))
        {
            // Text-only edits leave position, custom formatting, connection ids and drawing order intact.
            return previous with
            {
                Diagram = old == definition with { Links = old.Links } ? old : definition,
                Children = [.. previous.Children.Select(child => labels.TryGetValue(child.Id, out var label) && label != child.Text
                    ? child with { Text = label, RichText = null } : child)]
            };
        }

        var nodes = diagram.Nodes;
        var previousChildren = previous?.Children.ToDictionary(item => item.Id);
        var existingEdges = previous?.Children.Where(item => item.Connector is { Start: not null, End: not null })
            .GroupBy(item => (item.Connector!.Start!.ShapeId, item.Connector.End!.ShapeId))
            .ToDictionary(g => g.Key, g => g.First());
        int count = nodes.Length;
        var slots = nodes.Select((node, index) => (node.Id, index)).ToDictionary(n => n.Id, n => n.index);
        var levels = new int[count];
        var branches = new int[count];
        var parents = new int[count];
        int root = 0, branch = 0;
        for (int i = 0; i < count; i++)
        {
            parents[i] = nodes[i].ParentId is { } parent ? slots[parent] : -1;
            if (parents[i] >= 0) levels[i] = levels[parents[i]] + 1;
            branches[i] = levels[i] switch { 0 => root++, 1 => branch++, _ => branches[parents[i]] };
        }
        bool tree = diagram.Layout is SlideDiagramLayout.Hierarchy or SlideDiagramLayout.HorizontalTree;
        var positions = tree ? Tree(axesSwapped: diagram.Layout == SlideDiagramLayout.HorizontalTree)
            : diagram.Layout == SlideDiagramLayout.Cycle && count > 2 ? Ring() : Tiles();
        var shapes = new SlideObject[count];
        var result = ImmutableArray.CreateBuilder<SlideObject>();
        for (int i = 0; i < count; i++)
        {
            var node = nodes[i];
            var bounds = positions[i];
            var oldShape = previousChildren?.GetValueOrDefault(node.Id);
            var colors = Palette[(tree ? branches[i] : i) % Palette.Length];
            bool title = tree && levels[i] == 0;
            bool pale = tree && levels[i] >= 2 || node.Assistant;
            double points = Math.Clamp(Math.Min(bounds.Width / 5.4, bounds.Height * .34), 1, title ? 24 : 18);
            double dx = Math.Min(8, bounds.Width * .06), dy = Math.Min(4, bounds.Height * .08);
            var item = oldShape ?? new SlideObject(node.Id, SlideObjectKind.Rectangle, bounds);
            shapes[i] = item with
            {
                Bounds = bounds, Text = node.Text, RichText = item.Text == node.Text ? item.RichText : null,
                Color = pale ? colors.Ink : "#FFFFFF", Fill = title ? "#292959" : pale ? colors.Tint : colors.Fill,
                Bold = !pale, Alignment = ParagraphAlignment.Center, PointSize = Math.Round(points, 2),
                TextBox = new(dx, dy, dx, dy, SlideTextAnchor.Center, Fit: SlideTextFit.ShrinkText)
            };
        }
        for (int i = 0; i < count; i++)
        {
            int from = tree ? parents[i] : diagram.Layout == SlideDiagramLayout.Grid ? -1
                : i == 0 && diagram.Layout == SlideDiagramLayout.Cycle && count > 2 ? count - 1 : i - 1;
            if (from < 0) continue;
            var source = shapes[from];
            var target = shapes[i];
            double dx = source.Bounds.X - target.Bounds.X, dy = source.Bounds.Y - target.Bounds.Y;
            (int start, int end) = diagram.Layout switch
            {
                SlideDiagramLayout.Hierarchy => (2, 0),
                SlideDiagramLayout.HorizontalTree => (3, 1),
                _ when Math.Abs(dx) > Math.Abs(dy) => dx < 0 ? (3, 1) : (1, 3),
                _ => dy < 0 ? (2, 0) : (0, 2)
            };
            var link = new SlideConnector(tree ? SlideConnectorKind.OffsetElbow : SlideConnectorKind.Straight,
                new(source.Id, start), new(target.Id, end));
            var edge = existingEdges?.GetValueOrDefault((source.Id, target.Id)) ??
                new SlideObject(StableIds.From(id.ToString("N"), $"edge:{source.Id:N}:{target.Id:N}"),
                    SlideObjectKind.Line, new(0, 0, 0, 0), Color: "#8389AF", Stroke: "#8389AF") { IsDecorative = true };
            result.Add(SlideConnectorGeometry.Reposition(edge with
            {
                Rotation = diagram.Layout == SlideDiagramLayout.Hierarchy ? 90 : 0, Connector = link
            }, SlideConnectorGeometry.GetConnectionSites(source)[start], SlideConnectorGeometry.GetConnectionSites(target)[end]));
        }
        result.AddRange(shapes);
        return new(name, frame, result.ToImmutable()) { Diagram = definition };

        LogicalBounds[] Tree(bool axesSwapped)
        {
            int rows = levels.Max() + 1;
            var weights = new int[count];
            int leaves = 0;
            for (int i = count - 1; i >= 0; i--)
            {
                if (weights[i] == 0) weights[i] = 1;
                if (parents[i] >= 0) weights[parents[i]] += weights[i];
                else leaves += weights[i];
            }
            double breadth = (axesSwapped ? frame.Height : frame.Width) / leaves;
            double step = (axesSwapped ? frame.Width : frame.Height) / rows;
            double w = Math.Min(axesSwapped ? step * .74 : breadth * .88, frame.Width * .46);
            double h = Math.Min(axesSwapped ? breadth * .79 : step * .58, frame.Height * .28);
            var boxes = new LogicalBounds[count];
            var cursors = new int[count + 1];
            for (int i = 0; i < count; i++)
            {
                int first = cursors[parents[i] + 1];
                cursors[parents[i] + 1] += weights[i];
                cursors[i + 1] = first;
                double across = (first + weights[i] / 2d) * breadth;
                double along = (levels[i] + .5) * step;
                boxes[i] = Center(axesSwapped ? along : across, axesSwapped ? across : along, w, h);
            }
            return boxes;
        }

        LogicalBounds[] Tiles()
        {
            bool process = diagram.Layout != SlideDiagramLayout.Grid;
            int columns = process && count <= 5 && frame.Width >= frame.Height ? count
                : Math.Clamp((int)Math.Ceiling(Math.Sqrt(count * frame.Width / frame.Height / 2)), 1, count);
            int rows = (count + columns - 1) / columns;
            double w = frame.Width / columns, h = frame.Height / rows;
            var boxes = new LogicalBounds[count];
            for (int i = 0; i < count; i++)
            {
                int row = i / columns, column = i % columns;
                if (process && row % 2 == 1) column = columns - 1 - column;
                boxes[i] = Center((column + .5) * w, (row + .5) * h, Math.Min(frame.Width * .65, w * (process ? .8 : .93)),
                    Math.Min(frame.Height * .45, Math.Min(w * .65, h * (process ? .64 : .82))));
            }
            return boxes;
        }

        LogicalBounds[] Ring()
        {
            double k = Math.Sin(Math.PI / count) * .61;
            double ratio = k / (1 + k);
            var boxes = new LogicalBounds[count];
            for (int i = 0; i < count; i++)
            {
                double angle = 2 * Math.PI * i / count;
                boxes[i] = Center(frame.Width * (.5 + .49 * (1 - ratio) * Math.Sin(angle)),
                    frame.Height * (.5 - .49 * (1 - ratio) * Math.Cos(angle)), frame.Width * ratio, frame.Height * ratio * .82);
            }
            return boxes;
        }

        LogicalBounds Center(double x, double y, double width, double height) =>
            new(frame.X + x - width / 2, frame.Y + y - height / 2, width, height);
    }
}
