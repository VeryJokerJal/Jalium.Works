using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Path = Jalium.UI.Shapes.Path;

namespace Jalium.Works.PowerPoint;

[TemplatePart(Name = "PART_PictureOutlineEdges", Type = typeof(Path))]
[TemplatePart(Name = "PART_PictureOutlineNodes", Type = typeof(Path))]
[TemplatePart(Name = "PART_PictureOutlineGuide", Type = typeof(Path))]
public partial class SlideStage
{
    private const double OutlineHitRadius = 8;
    private Path? _pictureOutlineEdges, _pictureOutlineNodes, _pictureOutlineGuide;
    private PictureOutlineEdit? _pictureOutline;

    internal bool CanDrawPictureOutline => IsCroppingPicture && !IsDrawingPictureOutline &&
        _pictureOutlineEdges is not null && _pictureOutlineNodes is not null;
    internal bool IsDrawingPictureOutline => _pictureOutline is not null;
    internal bool CanFinishPictureOutline => _pictureOutline?.Path is not null;
    internal int PictureOutlineVertexCount => _pictureOutline?.Vertices.Count ?? 0;

    private SlideObject? PictureCropPreview => _pictureOutline is { } edit
        ? edit.Before with { PictureMask = SlidePictureMask.Rectangle, PictureMaskAdjustments = default, PictureOutline = edit.Path }
        : PictureCropDraft;

    private void BindPictureOutlineParts()
    {
        _pictureOutlineEdges = GetTemplateChild("PART_PictureOutlineEdges") as Path;
        _pictureOutlineNodes = GetTemplateChild("PART_PictureOutlineNodes") as Path;
        _pictureOutlineGuide = GetTemplateChild("PART_PictureOutlineGuide") as Path;
    }

    internal void BeginPictureOutline()
    {
        if (!CanDrawPictureOutline || _pictureCrop is not { } crop) return;
        if (IsDragging) CancelDrag();
        _pictureOutline = new(crop.Draft);
        Focus();
        UpdatePictureCrop();
    }

    internal void FinishPictureOutline()
    {
        if (_pictureCrop is not { } crop || _pictureOutline is not { Path: { } path } edit) return;
        if (edit.Before.PictureOutline?.SameAs(path) == true) path = edit.Before.PictureOutline;
        crop.Draft = crop.Draft with { PictureMask = SlidePictureMask.Rectangle, PictureMaskAdjustments = default, PictureOutline = path };
        CancelPictureOutline();
    }

    internal bool CancelPictureOutline()
    {
        if (_pictureOutline is not { } edit) return false;
        _pictureOutline = null;
        if (edit.Drag is not null && IsMouseCaptured) ReleaseMouseCapture();
        Focus();
        UpdatePictureCrop();
        return true;
    }

    internal void RemoveLastPictureOutlineVertex()
    {
        if (_pictureOutline is not { Vertices.Count: > 0, Drag: null } edit) return;
        edit.Vertices.RemoveAt(edit.Vertices.Count - 1);
        Focus();
        UpdateOutline(edit);
    }

    private bool StartPictureOutlinePoint(Point pointer, int clickCount)
    {
        if (_pictureOutline is not { } edit || _artwork is not { } artwork) return false;
        Focus();
        var view = artwork.Frame();
        if (view.Scale <= 0 || !view.Bounds.Contains(pointer) ||
            PointerInPicture(edit, view.DocumentPoint(pointer), clamp: false) is not { } vertex) return true;

        int existing = edit.Vertices.FindIndex(point => WithinRadius(ProjectOutlinePoint(edit, point, view), pointer));
        if (clickCount > 1 && CanFinishPictureOutline) FinishPictureOutline();
        else if (existing >= 0)
        {
            if (CaptureMouse()) edit.Drag = new(existing, edit.Vertices[existing],
                pointer - ProjectOutlinePoint(edit, edit.Vertices[existing], view));
        }
        else if (edit.Vertices.Count < SlidePicturePath.MaximumSegments - 1)
        {
            edit.Vertices.Add(vertex);
            UpdateOutline(edit);
        }
        return true;
    }

    private void MovePictureOutlinePointer(Point pointer)
    {
        if (_pictureOutline is not { } edit || _artwork?.Frame() is not { Scale: > 0 } view) return;
        edit.Hover = view.Bounds.Contains(pointer) && PointerInPicture(edit, view.DocumentPoint(pointer), clamp: false) is not null
            ? pointer : null;
        if (edit.Drag is { } drag && PointerInPicture(edit, view.DocumentPoint(pointer - drag.Offset), clamp: true) is { } point &&
            point != edit.Vertices[drag.Index])
        {
            edit.Vertices[drag.Index] = point;
            UpdateOutline(edit);
        }
        else RefreshPictureOutlineOverlay();
    }

    private void EndPictureOutlineDrag(Point pointer)
    {
        if (_pictureOutline is not { Drag: not null } edit) return;
        MovePictureOutlinePointer(pointer);
        edit.Drag = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        PictureCropChanged?.Invoke();
    }

    private bool CancelPictureOutlineDrag()
    {
        if (_pictureOutline is not { Drag: { } drag } edit) return false;
        edit.Drag = null;
        edit.Vertices[drag.Index] = drag.Before;
        edit.Rebuild();
        return true;
    }

    private void UpdateOutline(PictureOutlineEdit edit)
    {
        edit.Rebuild();
        UpdatePictureCrop();
    }

    private void RefreshPictureOutlineOverlay()
    {
        Geometry? edges = null, nodes = null, guide = null;
        if (_pictureOutline is { Vertices.Count: > 0 } edit && _artwork is { } artwork && _transformLayer is { } layer &&
            artwork.Frame() is { Scale: > 0 } view)
        {
            var vertices = edit.Vertices.Select(point => artwork.TranslatePoint(ProjectOutlinePoint(edit, point, view), layer)).ToArray();
            edges = Edges(vertices, edit.ShowClosed);
            var handles = new GeometryGroup();
            for (int index = 0; index < vertices.Length; index++)
            {
                double radius = index == 0 || edit.Drag?.Index == index ? 4.5 : 3.5;
                handles.Children.Add(new EllipseGeometry(vertices[index], radius, radius));
            }
            nodes = handles;
            if (edit.Drag is null && !edit.ShowClosed && edit.Hover is { } hover)
                guide = Edges([vertices[^1], artwork.TranslatePoint(hover, layer)], false);
        }
        UpdatePart(_pictureOutlineEdges, edges);
        UpdatePart(_pictureOutlineNodes, nodes);
        UpdatePart(_pictureOutlineGuide, guide);

        static Geometry? Edges(Point[] points, bool close)
        {
            if (points.Length < 2) return null;
            var path = new PathGeometry();
            var figure = new PathFigure { StartPoint = points[0], IsClosed = close, IsFilled = false };
            for (int index = 1; index < points.Length; index++) figure.Segments.Add(new LineSegment { Point = points[index] });
            path.Figures.Add(figure);
            return path;
        }

        static void UpdatePart(Path? part, Geometry? geometry)
        {
            if (part is null) return;
            part.Data = geometry;
            part.Visibility = UiState.Visible(geometry is not null);
        }
    }

    private static SlidePicturePathPoint? PointerInPicture(PictureOutlineEdit edit, Point documentPoint, bool clamp)
    {
        var picture = edit.Before;
        var frame = picture.Bounds;
        var unrotated = Unrotate(picture, documentPoint);
        double x = (unrotated.X - frame.X) / frame.Width, y = (unrotated.Y - frame.Y) / frame.Height;
        if (!clamp && (x is < 0 or > 1 || y is < 0 or > 1)) return null;
        if (picture.FlipHorizontal) x = 1 - x;
        if (picture.FlipVertical) y = 1 - y;
        return new((long)Math.Round(Math.Clamp(x, 0, 1) * edit.Width), (long)Math.Round(Math.Clamp(y, 0, 1) * edit.Height));
    }

    private static Point ProjectOutlinePoint(PictureOutlineEdit edit, SlidePicturePathPoint point, (Rect Bounds, double Scale) view)
    {
        var picture = edit.Before;
        var frame = picture.Bounds;
        double x = ((double)point.X / edit.Width - .5) * frame.Width * (picture.FlipHorizontal ? -1 : 1);
        double y = ((double)point.Y / edit.Height - .5) * frame.Height * (picture.FlipVertical ? -1 : 1);
        var (dx, dy) = SlideObjectTree.Rotate(x, y, picture.Rotation);
        return new(view.Bounds.X + (frame.X + frame.Width / 2 + dx) * view.Scale,
            view.Bounds.Y + (frame.Y + frame.Height / 2 + dy) * view.Scale);
    }

    private static bool WithinRadius(Point node, Point pointer)
    {
        var delta = node - pointer;
        return delta.X * delta.X + delta.Y * delta.Y <= OutlineHitRadius * OutlineHitRadius;
    }

    private sealed class PictureOutlineEdit
    {
        internal PictureOutlineEdit(SlideObject before)
        {
            Before = before;
            if (before.PictureOutline is { Segments.Length: >= 4 } path &&
                path.Segments.Skip(1).SkipLast(1).All(segment => segment.Command == SlidePicturePathCommand.LineTo))
            {
                Width = path.Width;
                Height = path.Height;
                Vertices.AddRange(path.Segments.SkipLast(1).Select(segment => segment.End));
                Path = path;
                _closed = true;
            }
        }

        internal SlideObject Before { get; }
        internal long Width { get; } = 1_000_000;
        internal long Height { get; } = 1_000_000;
        internal List<SlidePicturePathPoint> Vertices { get; } = [];
        internal SlidePicturePath? Path { get; private set; }
        internal bool ShowClosed => _closed && Vertices.Count >= 3;
        private readonly bool _closed;
        internal Point? Hover { get; set; }
        internal OutlineDrag? Drag { get; set; }

        internal void Rebuild() => Path = SlidePicturePath.CreatePolygon(Width, Height, Vertices.ToImmutableArray());
    }

    private sealed record OutlineDrag(int Index, SlidePicturePathPoint Before, Vector Offset);
}
