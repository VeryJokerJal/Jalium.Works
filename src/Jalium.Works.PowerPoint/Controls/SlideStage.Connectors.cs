using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Path = Jalium.UI.Shapes.Path;

namespace Jalium.Works.PowerPoint;

[TemplatePart(Name = "PART_ConnectorLayer", Type = typeof(Canvas))]
[TemplatePart(Name = "PART_ConnectorRoute", Type = typeof(Path))]
[TemplatePart(Name = "PART_ConnectorStart", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_ConnectorEnd", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_ConnectorSnap", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_ConnectorHint", Type = typeof(ContentControl))]
public partial class SlideStage
{
    private const double ConnectorSnapRadius = 13;
    private const double ConnectorHandleRadius = 9;
    private Canvas? _connectorLayer;
    private Path? _connectorRoute;
    private FrameworkElement? _connectorStart, _connectorEnd, _connectorSnap;
    private ContentControl? _connectorHint;
    private ConnectorPlacement? _connectorPlacement;
    private ConnectorEndpointDrag? _connectorDrag;
    private ConnectorPick? _connectorHover;
    private Slide? _connectorPreview;

    internal event Action<Slide, Slide, Guid?>? ConnectorCompleted;
    internal event Action? ConnectorModeChanged;
    internal bool IsPlacingConnector => _connectorPlacement is not null;

    private void BindConnectorParts()
    {
        _connectorLayer = GetTemplateChild("PART_ConnectorLayer") as Canvas;
        _connectorRoute = GetTemplateChild("PART_ConnectorRoute") as Path;
        _connectorStart = GetTemplateChild("PART_ConnectorStart") as FrameworkElement;
        _connectorEnd = GetTemplateChild("PART_ConnectorEnd") as FrameworkElement;
        _connectorSnap = GetTemplateChild("PART_ConnectorSnap") as FrameworkElement;
        _connectorHint = GetTemplateChild("PART_ConnectorHint") as ContentControl;
    }

    internal bool BeginConnector(SlideConnectorKind kind, SlideObjectLocation? focus)
    {
        if (_readOnly || _slide is not { } slide || _artwork is null || _connectorLayer is null || ConnectorCompleted is null)
            return false;
        CancelAnimationPathInput();
        CancelPictureCrop();
        StopMorphPreview();
        StopAnimationPreview();
        CancelConnectorInput();
        if (IsDragging) CancelDrag();
        SelectGuide(null);

        SlideObject? parent = focus is { IsVisible: true, CanTransform: true } location ? location.Parent : null;
        _connectorPlacement = new(slide, kind, parent, ConnectorSites(parent?.Group?.Children ?? slide.Objects, parent));
        Focus();
        DrawScene();
        ConnectorModeChanged?.Invoke();
        return true;
    }

    internal bool CancelConnectorInput()
    {
        if (_connectorPlacement is null && _connectorDrag is null) return false;
        bool wasPlacing = IsPlacingConnector;
        bool release = _connectorDrag is not null;
        _connectorPlacement = null;
        _connectorDrag = null;
        _connectorHover = null;
        _connectorPreview = null;
        if (release && IsMouseCaptured) ReleaseMouseCapture();
        DrawScene();
        if (wasPlacing) ConnectorModeChanged?.Invoke();
        return true;
    }

    private SlideObjectLocation? SelectedConnector => _layoutSelection?.Items is [{ Location: { Source.Connector: not null } connector }]
        ? connector : null;

    private bool ConnectorCursor(Point point)
    {
        if (_readOnly || _artwork?.Frame() is not { Scale: > 0 } view) return false;
        return _connectorDrag is not null || IsPlacingConnector && view.Bounds.Contains(point) || ConnectorHandleAt(point).HasValue;
    }

    private bool? ConnectorHandleAt(Point pointer)
    {
        if (!CanEditConnectorHandles || SelectedConnector is not { } location ||
            _artwork?.Frame() is not { Scale: > 0 } view ||
            !view.Bounds.Contains(pointer)) return null;
        var (start, end) = SlideConnectorGeometry.GetEndpoints(location.Projected);
        double first = DistanceSquared(pointer, ConnectorScreen(start, view));
        double last = DistanceSquared(pointer, ConnectorScreen(end, view));
        return Math.Min(first, last) <= ConnectorHandleRadius * ConnectorHandleRadius ? first <= last : null;
    }

    private bool CanEditConnectorHandles => !_readOnly && !IsPlacingConnector && !IsCroppingPicture &&
        !IsMorphPreviewRunning && _stopAnimationPreview is null && !IsDrawingAnimationPath && ActiveGuide() is null && _guideDrag is null;

    private bool PressConnector(Point pointer, MouseButtonEventArgs args)
    {
        if (_connectorPlacement is { } placement && _artwork?.Frame() is { Scale: > 0 } view)
        {
            if (!view.Bounds.Contains(pointer) || args.ClickCount != 1) return true;
            Focus();
            var pick = PickConnectorPoint(pointer, view, placement.Parent, placement.Sites, args.KeyboardModifiers);
            _connectorHover = pick;
            if (placement.Start is null)
            {
                placement.Start = pick;
                RefreshConnectorOverlay();
                return true;
            }
            var start = placement.Start.Value;
            if (!CanConnect(start.Point, pick.Point)) return true;
            var id = Guid.NewGuid();
            var connector = new SlideConnector(placement.Kind, start.Anchor, pick.Anchor);
            var updated = SlideConnectorEditing.Add(placement.Slide, id, start.Point, pick.Point, connector, placement.Parent?.Id);
            CancelConnectorInput();
            ConnectorCompleted?.Invoke(placement.Slide, updated, id);
            return true;
        }

        if (ConnectorHandleAt(pointer) is not { } atStart || SelectedConnector is not { } selected || _slide is not { } slide)
            return false;
        if (args.ClickCount != 1 || CommitCanvasInput?.Invoke() == false || !ReferenceEquals(slide, _slide) ||
            _artwork?.Frame() is not { Scale: > 0 } selectedView) return true;
        Focus();
        if (CaptureMouse())
        {
            var (start, end) = SlideConnectorGeometry.GetEndpoints(selected.Projected);
            var grip = ConnectorScreen(atStart ? start : end, selectedView);
            var sites = ConnectorSites(selected.Layer, selected.Parent);
            _connectorDrag = new(slide, selected, atStart, pointer, pointer - grip, sites);
        }
        return true;
    }

    private bool MoveConnector(Point pointer, ModifierKeys modifiers)
    {
        if (_artwork?.Frame() is not { Scale: > 0 } view) return false;
        if (_connectorDrag is { } drag)
        {
            _connectorPreview = null;
            _connectorHover = null;
            if (DistanceSquared(pointer, drag.Origin) >= 9)
            {
                var item = drag.Location.Source;
                var info = item.Connector!;
                var pick = PickConnectorPoint(pointer - drag.Grab, view, drag.Location.Parent, drag.Sites, modifiers);
                var (start, end) = SlideConnectorGeometry.GetEndpoints(item);
                _connectorHover = pick;
                var fixedPoint = drag.AtStart ? end : start;
                if (CanConnect(pick.Point, fixedPoint))
                {
                    var updated = SlideConnectorEditing.Update(drag.Slide, item.Id, drag.AtStart ? pick.Point : start,
                        drag.AtStart ? end : pick.Point, drag.AtStart ? pick.Anchor : info.Start, drag.AtStart ? info.End : pick.Anchor);
                    if (!ReferenceEquals(updated, drag.Slide)) _connectorPreview = updated;
                }
            }
            DrawScene();
            return true;
        }
        if (_connectorPlacement is not { } placement) return false;
        _connectorHover = view.Bounds.Contains(pointer)
            ? PickConnectorPoint(pointer, view, placement.Parent, placement.Sites, modifiers) : null;
        RefreshConnectorOverlay();
        return true;
    }

    private bool ReleaseConnector(Point pointer, ModifierKeys modifiers)
    {
        if (_connectorDrag is not { } drag) return IsPlacingConnector;
        MoveConnector(pointer, modifiers);
        var updated = _connectorPreview;
        CancelConnectorInput();
        if (updated is not null) ConnectorCompleted?.Invoke(drag.Slide, updated, null);
        return true;
    }

    private void ClearConnectorHover()
    {
        if (!IsPlacingConnector || _connectorHover is null) return;
        _connectorHover = null;
        RefreshConnectorOverlay();
    }

    private void RefreshConnectorOverlay()
    {
        if (_connectorLayer is not { } layer || _artwork is not { } artwork ||
            artwork.Frame() is not { Scale: > 0 } view) return;
        Geometry? route = null;
        Point? start = null, end = null, snap = null;
        string? hint = null;
        if (_connectorPlacement is { } placement)
        {
            hint = placement.Start is null ? "选择起点 · Esc 取消" : "选择终点 · Esc 取消";
            if (placement.Start is { } first)
            {
                start = ToOverlay(first.Projected);
                if (_connectorHover is { } last && CanConnect(first.Point, last.Point))
                {
                    var item = SlideConnectorGeometry.WithEndpoints(
                        new SlideObject(Guid.Empty, SlideObjectKind.Line, new(0, 0, 1, 1))
                        {
                            Connector = new(placement.Kind, first.Anchor, last.Anchor)
                        }, first.Point, last.Point);
                    if (placement.Parent is { } parent) item = SlideObjectTree.Place(parent, item);
                    route = ConnectorRouteGeometry(SlideConnectorGeometry.GetTransformedPath(item).Select(ToOverlay));
                }
            }
            if (_connectorHover is { Anchor: not null } candidate) snap = ToOverlay(candidate.Projected);
        }
        else if (CanEditConnectorHandles && SelectedConnector is { } location)
        {
            var item = (_connectorPreview ?? _objectPreview?.Slide) is { } draft &&
                SlideObjectTree.Find(draft.Objects, location.Source.Id) is { } changed
                ? changed.Projected : location.Projected;
            var (first, last) = SlideConnectorGeometry.GetEndpoints(item);
            start = ToOverlay(first);
            end = ToOverlay(last);
            if (_connectorDrag is not null && _connectorHover is { Anchor: not null } candidate)
                snap = ToOverlay(candidate.Projected);
        }

        if (_connectorRoute is { } line)
        {
            line.Data = route;
            line.Visibility = UiState.Visible(route is not null);
        }
        if (_connectorHint is { } readout)
        {
            readout.Content = hint;
            readout.Visibility = UiState.Visible(hint is not null);
            if (hint is not null)
            {
                readout.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var bottom = artwork.TranslatePoint(new Point(view.Bounds.Left + view.Bounds.Width / 2, view.Bounds.Bottom), layer);
                Canvas.SetLeft(readout, Math.Clamp(bottom.X - readout.DesiredSize.Width / 2, 4,
                    Math.Max(4, layer.ActualWidth - readout.DesiredSize.Width - 4)));
                Canvas.SetTop(readout, Math.Max(4, bottom.Y - readout.DesiredSize.Height - 8));
            }
        }
        Position(_connectorStart, start);
        Position(_connectorEnd, end);
        Position(_connectorSnap, snap);

        Point ToOverlay(SlideConnectorPoint point) => artwork.TranslatePoint(ConnectorScreen(point, view), layer);

        void Position(FrameworkElement? part, Point? center)
        {
            if (part is null) return;
            bool visible = center is { } point && new Rect(0, 0, layer.ActualWidth, layer.ActualHeight).Contains(point);
            part.Visibility = UiState.Visible(visible);
            if (!visible) return;
            Canvas.SetLeft(part, center!.Value.X - part.Width / 2);
            Canvas.SetTop(part, center.Value.Y - part.Height / 2);
        }
    }

    private static Geometry? ConnectorRouteGeometry(IEnumerable<Point> points)
    {
        using var pathPoints = points.GetEnumerator();
        if (!pathPoints.MoveNext()) return null;
        var figure = new PathFigure { StartPoint = pathPoints.Current, IsFilled = false };
        while (pathPoints.MoveNext()) figure.Segments.Add(new LineSegment { Point = pathPoints.Current });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static ImmutableArray<ConnectorSite> ConnectorSites(ImmutableArray<SlideObject> layer, SlideObject? parent)
    {
        var sites = ImmutableArray.CreateBuilder<ConnectorSite>();
        for (int index = layer.Length - 1; index >= 0; index--)
        {
            var shape = layer[index];
            if (shape.Hidden || shape.Connector is not null) continue;
            var points = SlideConnectorGeometry.GetConnectionSites(shape);
            if (points.IsEmpty) continue;
            var displayed = parent is null ? points : SlideConnectorGeometry.GetConnectionSites(SlideObjectTree.Place(parent, shape));
            for (int site = 0; site < points.Length; site++)
                sites.Add(new(points[site], displayed[site], new(shape.Id, site)));
        }
        return sites.ToImmutable();
    }

    private static ConnectorPick PickConnectorPoint(Point pointer, (Rect Bounds, double Scale) view, SlideObject? parent,
        ImmutableArray<ConnectorSite> sites, ModifierKeys modifiers)
    {
        double distance = ConnectorSnapRadius * ConnectorSnapRadius;
        ConnectorSite? nearest = null;
        if ((modifiers & ModifierKeys.Alt) == 0)
        {
            foreach (var site in sites)
            {
                var screen = ConnectorScreen(site.Projected, view);
                if (!view.Bounds.Contains(screen)) continue;
                double delta = DistanceSquared(screen, pointer);
                if (delta >= distance) continue;
                distance = delta;
                nearest = site;
            }
        }
        if (nearest is { } snapped) return new(snapped.Local, snapped.Projected, snapped.Anchor);
        var free = view.DocumentPoint(new Point(Math.Clamp(pointer.X, view.Bounds.Left, view.Bounds.Right),
            Math.Clamp(pointer.Y, view.Bounds.Top, view.Bounds.Bottom)));
        var projected = new SlideConnectorPoint(free.X, free.Y);
        return new(ToConnectorLayer(projected, parent), projected, null);
    }

    private Point ConnectorClickablePoint(SlideObject item)
    {
        if (_artwork is not { } artwork || artwork.Frame() is not { Scale: > 0 } view)
            return new(double.NaN, double.NaN);
        var path = SlideConnectorGeometry.GetTransformedPath(item);
        var viewport = Rect.Intersect(view.Bounds, new Rect(0, 0, artwork.ActualWidth, artwork.ActualHeight));
        double longest = 0;
        Point? candidate = null;
        for (int index = 1; index < path.Length; index++)
        {
            var a = ConnectorScreen(path[index - 1], view);
            var b = ConnectorScreen(path[index], view);
            var middle = new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            double length = DistanceSquared(a, b);
            if (!viewport.Contains(middle) || length <= longest) continue;
            longest = length;
            candidate = middle;
        }
        return candidate is { } point ? artwork.PointToScreen(point) : new(double.NaN, double.NaN);
    }

    private static Point ConnectorScreen(SlideConnectorPoint point, (Rect Bounds, double Scale) view) =>
        new(view.Bounds.Left + point.X * view.Scale, view.Bounds.Top + point.Y * view.Scale);

    private static SlideConnectorPoint ToConnectorLayer(SlideConnectorPoint point, SlideObject? parent)
    {
        if (parent?.Group is not { ChildBounds: var space }) return point;
        var frame = parent.Bounds;
        var (x, y) = SlideObjectTree.Rotate(point.X - frame.X - frame.Width / 2, point.Y - frame.Y - frame.Height / 2, -parent.Rotation);
        return new(space.X + space.Width / 2 + x / ConnectorAxisScale(space.Width, frame.Width, parent.FlipHorizontal),
            space.Y + space.Height / 2 + y / ConnectorAxisScale(space.Height, frame.Height, parent.FlipVertical));
    }

    private static double ConnectorAxisScale(double source, double target, bool flip) =>
        (source == 0 ? 1 : target / source) * (flip ? -1 : 1);

    private static bool CanConnect(SlideConnectorPoint start, SlideConnectorPoint end) => start != end &&
        SlideObjectTree.ValidFrame(new(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y),
            Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y)));
    private static double DistanceSquared(Point first, Point second)
    {
        var delta = first - second;
        return delta.X * delta.X + delta.Y * delta.Y;
    }

    private readonly record struct ConnectorPick(SlideConnectorPoint Point, SlideConnectorPoint Projected, SlideConnectorAnchor? Anchor);
    private readonly record struct ConnectorSite(SlideConnectorPoint Local, SlideConnectorPoint Projected, SlideConnectorAnchor Anchor);
    private sealed record ConnectorPlacement(Slide Slide, SlideConnectorKind Kind, SlideObject? Parent, ImmutableArray<ConnectorSite> Sites)
    {
        internal ConnectorPick? Start { get; set; }
    }

    private sealed record ConnectorEndpointDrag(Slide Slide, SlideObjectLocation Location, bool AtStart, Point Origin, Vector Grab,
        ImmutableArray<ConnectorSite> Sites);
}
