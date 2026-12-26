using System.Globalization;
using System.Text;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Sdk.UI;
using static Jalium.Works.Sdk.UI.UiState;

namespace Jalium.Works.Visio;

public sealed partial class VisioWorkspace
{
    private sealed class PaletteItem
    {
        public string Name { get; }
        public string Help => $"插入{Name}，也可以拖到绘图页";
        public Geometry? Shape { get; }
        public Geometry? Detail { get; }
        public Brush Edge { get; }
        public Brush Fill { get; }
        public WorksCommand Insert { get; }
        internal DiagramMaster Master { get; }
        public string Group { get; }
        public Visibility Heading { get; }

        internal PaletteItem(View view, DiagramMaster master, bool first = false)
        {
            Name = master.Name;
            Master = master;
            Group = master.Stencil;
            Heading = Visible(first);
            var node = new DiagramShape(Guid.Empty, Guid.Empty, master.Id, 0, 0, "");
            var glyph = DiagramDrawing.Shape(VisioSdk.Resolve(node, master));
            double zoom = Math.Min(30 / master.Width, 20 / master.Height);
            Shape = Geometry.Parse(DiagramDrawing.Data(glyph.Outline, zoom));
            Detail = glyph.Detail.Length == 0 ? null : Geometry.Parse(DiagramDrawing.Data(glyph.Detail, zoom));
            Edge = UiState.Brush(master.Stroke);
            Fill = UiState.Brush(master.Fill);
            Insert = new(() => view.Insert(master));
        }
    }

    private sealed class Caption(DiagramCaption caption, double zoom, bool badge)
    {
        public double Left => caption.Box.X * zoom;
        public double Top => caption.Box.Y * zoom;
        public double Width => caption.Box.Width * zoom;
        public double Height => caption.Box.Height * zoom;
        public double Size => Math.Clamp(caption.Size * zoom, 1, 80);
        public string Text => caption.Text;
        public Brush? Paper { get; } = badge ? UiState.Brush("#FFFFFF") : null;
        public Brush Ink { get; } = UiState.Brush(caption.Ink);
        public FontWeight Weight => caption.Bold ? FontWeights.Bold : FontWeights.Medium;
    }

    private sealed class DrawingItem : Bindable
    {
        internal Guid Id { get; }
        internal DiagramFigure? Figure { get; }
        internal bool Locked { get; }
        public double Left { get; }
        public double Top { get; }
        public double Width { get; }
        public double Height { get; }
        public double StrokeWidth { get; }
        public string Name { get; }
        public Geometry? Outline { get; }
        public Geometry? Detail { get; }
        public Brush? Fill { get; }
        public Brush Edge { get; }
        public Brush? Arrow { get; }
        public Brush? Rule { get; }
        public Caption[] Labels { get; }
        public WorksCommand Select { get; }
        private bool marked;
        public bool Marked { get => marked; set { if (Set(ref marked, value)) Notify(nameof(Marker)); } }
        public Visibility Marker => Visible(marked);
        private bool selected;
        public bool Selected { get => selected; set => Set(ref selected, value); }

        internal DrawingItem(View view, DiagramArtwork art, double zoom, DiagramBounds bounds, DiagramFigure? figure, bool locked)
        {
            Id = art.Id;
            Figure = figure;
            Locked = locked;
            Left = bounds.X * zoom;
            Top = bounds.Y * zoom;
            Width = bounds.Width * zoom;
            Height = bounds.Height * zoom;
            Name = string.IsNullOrWhiteSpace(art.Title) ? figure?.Master.Name ?? "连线" : art.Title;
            StrokeWidth = Math.Max(1, (art.IsLine ? 1.7 : 1.45) * zoom);
            Outline = Geometry.Parse(DiagramDrawing.Data(art.Outline, zoom));
            Detail = art.Detail.Length == 0 ? null : Geometry.Parse(DiagramDrawing.Data(art.Detail, zoom));
            Fill = art.Fill is { } fill ? UiState.Brush(fill) : null;
            Edge = UiState.Brush(art.Stroke);
            Arrow = art.IsLine ? Edge : null;
            Rule = art.IsLine ? null : Edge;
            Labels = art.Labels.Select(label => new Caption(label, zoom, art.IsLine)).ToArray();
            Select = new(() => view.Select(Id));
            selected = view.Selected == Id;
        }
    }

    private sealed partial class View
    {
        public PaletteItem[] Palette { get; private set; } = [];
        public DrawingItem[] Backgrounds { get; private set; } = [];
        public DrawingItem[] Nodes { get; private set; } = [];
        public DrawingItem[] Lines { get; private set; } = [];
        public Geometry? GridLines { get; private set; }
        public Visibility GridVisibility => Visible(ShowGrid);
        public double PaperWidth => Scene is null ? 0 : Page.Width * zoom;
        public double PaperHeight => Scene is null ? 0 : Page.Height * zoom;
        internal double Factor => zoom;

        private void BuildGallery()
        {
            if (Templates.Length > 0) return;
            Templates = [Card("流程图", DiagramTemplate.Flowchart), Card("组织结构图", DiagramTemplate.Organization),
                Card("跨职能泳道", DiagramTemplate.Swimlane), Card("UML 类图", DiagramTemplate.ClassDiagram),
                Card("网络拓扑", DiagramTemplate.Network), Card("办公平面图", DiagramTemplate.FloorPlan)];
            Notify(nameof(Templates));

            TemplateCard Card(string name, DiagramTemplate type)
            {
                var document = VisioSdk.Create(name, type);
                var page = document.Pages[0];
                var preview = VisioSdk.GetScene(document, page.Id);
                var shapes = preview.Figures.ToDictionary(f => f.Shape.Id);
                var items = DiagramArtwork.Build(preview).Select(art =>
                {
                    shapes.TryGetValue(art.Id, out var figure);
                    return new DrawingItem(this, art with { Labels = [] }, 156 / page.Width,
                        figure?.Bounds ?? new(0, 0, page.Width, page.Height), figure, true);
                }).ToArray();
                return new(name, items, new(() => AddPage(name, type)));
            }
        }

        private void Draw()
        {
            if (Scene is null) return;
            var hidden = Page.Layers.Where(layer => layer.Locked).Select(layer => layer.Id).ToHashSet();
            var figures = Scene.Figures.Select(f => new DrawingItem(this, DiagramArtwork.Shape(f), zoom,
                f.Bounds, f, hidden.Contains(f.Shape.LayerId))).ToArray();
            Backgrounds = figures.Where(f => f.Figure!.Shape.IsContainer).ToArray();
            Nodes = figures.Where(f => !f.Figure!.Shape.IsContainer).ToArray();
            Lines = Scene.Routes.Select(route => new DrawingItem(this, DiagramArtwork.Edge(route, Page), zoom,
                new(0, 0, Page.Width, Page.Height), null, hidden.Contains(route.Connector.LayerId))).ToArray();
            MarkObjects();
            var grid = new StringBuilder();
            double step = 24 * zoom;
            while (step < 14) step *= 2;
            for (double x = step; x < PaperWidth; x += step)
                grid.Append(CultureInfo.InvariantCulture, $"M {x:0.###},0 L {x:0.###},{PaperHeight:0.###} ");
            for (double y = step; y < PaperHeight; y += step)
                grid.Append(CultureInfo.InvariantCulture, $"M 0,{y:0.###} L {PaperWidth:0.###},{y:0.###} ");
            GridLines = grid.Length == 0 ? null : Geometry.Parse(grid.ToString());
            Changed(nameof(PaperWidth), nameof(PaperHeight), nameof(GridLines), nameof(Backgrounds), nameof(Lines),
                nameof(Nodes), nameof(Zoom), nameof(Fitted));
        }

        private void ZoomBy(double amount)
        {
            fit = amount == 0;
            if (fit) UpdateFit();
            else zoom = Math.Clamp(zoom * amount, .04, 3);
            Draw();
        }

        internal void Select(Guid? id)
        {
            if (!Guard()) return;
            if (Connecting && id is { } key && Scene!.Figures.Any(f => f.Shape.Id == key && !f.Shape.IsContainer))
            {
                if (connectionStart is { } start)
                {
                    if (start == key) { Message = "请选择另一个形状作为终点。"; return; }
                    Connect(start, key);
                    return;
                }
                connectionStart = key;
                Message = "已选起点，请选择终点。按 Esc 取消";
            }
            else
            {
                ResetTool();
                Message = id is null ? "选择形状或从模具拖入新形状" : "拖动或按方向键移动形状，按 F2 编辑文字";
            }
            Selected = id;
            foreach (var item in Nodes.Concat(Lines)) item.Selected = item.Id == id;
            ReadInspector();
            if (reviewing) CancelPost();
            else if (Selected is not null && !compact) SetInspector(true);
            if (Route is not null) Message = "已选择连线，可编辑名称、连接点和折点";
        }

        internal void PickAt(DiagramPoint position)
        {
            if (!Guard()) return;
            if (placingBend && Route is { } route)
            {
                SetBends(route.Connector.Waypoints.Add(position));
                return;
            }
            double range = 6 / zoom;
            foreach (var line in Scene!.Routes.Reverse())
            {
                if (line.Connector.Label.Length > 0 && DiagramDrawing.Connection(line).LabelBox.Inside(position))
                {
                    Select(line.Connector.Id);
                    return;
                }
                for (int i = 1; i < line.Points.Length; i++)
                {
                    var a = line.Points[i - 1];
                    var b = line.Points[i];
                    var bounds = new DiagramBounds(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
                    if (!bounds.Expand(range).Inside(position)) continue;
                    Select(line.Connector.Id);
                    return;
                }
            }
            Select(null);
        }
    }
}
