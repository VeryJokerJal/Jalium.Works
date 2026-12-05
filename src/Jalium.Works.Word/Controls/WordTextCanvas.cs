using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

/// <summary>Renders document objects at the Word editor's text positions.</summary>
public sealed partial class WordTextCanvas : RichTextBox
{
    private const double DipsPerPoint = 96d / 72d;
    internal const string DefaultObjectFont = "Segoe UI Symbol";
    private static readonly string[] ObjectFonts =
        [DefaultObjectFont, "monospace", "DejaVu Sans Mono", "Liberation Mono", "Menlo", "Courier New"];
    private readonly RasterImageStore _images = new();
    private readonly List<PicturePosition> _positions = [];
    private readonly List<PictureFrame> _frames = [];
    private readonly Dictionary<Guid, PictureCrop> _crops = [];
    private IReadOnlyDictionary<Guid, RasterAsset>? _assets;
    private ScrollViewer? _scroll;
    private Rect _frameRegion = Rect.Empty;
    private Size _frameSize;
    private bool _positionsDirty = true;
    private (string Family, double AdvancePerEm, double BaselineFraction)? _objectFont;

    internal string ObjectFontFamily => ObjectFont.Family;

    private (string Family, double AdvancePerEm, double BaselineFraction) ObjectFont => _objectFont ??= MeasureObjectFont();

    private static (string Family, double AdvancePerEm, double BaselineFraction) MeasureObjectFont()
    {
        // Some fonts, including the Linux sans-serif fallback, give U+FFFC no advance.
        // Keep U+FFFC as the editable object position and use a face with a measurable advance.
        const double sampleSize = 32;
        foreach (string family in ObjectFonts)
        {
            var sample = new FormattedText(WordEditor.PictureReplacement.ToString(), family, sampleSize);
            if (TextMeasurement.MeasureText(sample) && sample.Width is > 8 and < 64)
            {
                double baseline = sample.LineHeight > 0 ? Math.Clamp(sample.Ascent / sample.LineHeight, 0, 1) : .8;
                return (family, sample.Width / sampleSize, baseline);
            }
        }

        return OperatingSystem.IsWindows() ? (DefaultObjectFont, .9, .8) : ("monospace", .6, .8);
    }

    public WordTextCanvas()
    {
        TextChanged += (_, _) => InvalidatePictures();
        RequestBringIntoView += BringCaretIntoView;
        Loaded += (_, _) => { BindScrollViewer(); RequestInlineTableLayout(); };
        SizeChanged += (_, args) =>
        {
            _inlineTableTops.Clear();
            if (args.WidthChanged) RequestInlineTableLayout();
        };
        Unloaded += (_, _) =>
        {
            SetScrollViewer(null);
            ReleaseInlineTables();
            _images.Dispose();
            ClearEquationPreviews();
            _crops.Clear();
            if (_assets is not null) _images.Update(_assets);
            _frameRegion = Rect.Empty;
        };
    }

    internal void SetPictureAssets(IReadOnlyDictionary<Guid, RasterAsset>? assets)
    {
        if (ReferenceEquals(_assets, assets)) return;
        _assets = assets;
        if (assets is null)
        {
            _images.Dispose();
            _crops.Clear();
        }
        else _images.Update(assets);
        InvalidatePictures();
    }

    internal void InvalidatePictures()
    {
        _inlineTableTops.Clear();
        _positionsDirty = true;
        _frameRegion = Rect.Empty;
        InvalidateVisual();
    }

    internal bool HasPictureAsset(Guid assetId) => _assets?.ContainsKey(assetId) == true;

    internal double PictureSlotFontSize(TextPicture picture, double pageWidth)
    {
        double advance = ObjectFont.AdvancePerEm;
        var (width, height) = PreviewLimits(picture);
        // Keep the indivisible one-character slot inside the editor's text width.
        width = Math.Min(width, Math.Max(1, pageWidth * .8));
        var frame = picture.Layout(width / DipsPerPoint, height / DipsPerPoint);
        double desired = Math.Max(frame.Width * DipsPerPoint / advance, frame.Height * DipsPerPoint * .8);
        return Math.Clamp(desired, 1, Math.Max(1, width / advance));
    }

    internal Guid? PictureAt(Point position)
    {
        if (_positionsDirty) return null;
        foreach (var frame in _frames)
            if (frame.Bounds.Contains(position)) return frame.Picture.Id;
        return null;
    }

    internal void BringPictureIntoView(TextPointer position, TextPicture picture)
    {
        var slot = position.GetCharacterRect(LogicalDirection.Forward);
        var bounds = PictureBounds(slot, picture, out _);
        if (!bounds.IsEmpty) BringIntoView(bounds);
    }

    protected override void OnPostRender(DrawingContext drawingContext)
    {
        base.OnPostRender(drawingContext);
        DrawPresence(drawingContext);
        bool hasMarkers = _hasEquations || _hasControls || _assets?.Count > 0;
        if (_inlineTableSlots.Count == 0 && !hasMarkers || RenderSize.Width <= 0 || RenderSize.Height <= 0)
            return;
        var viewport = VisibleViewport();
        if (viewport.IsEmpty || viewport.Width <= 0 || viewport.Height <= 0) return;
        DrawInlineTables(drawingContext, viewport);
        if (!hasMarkers) return;
        if (_positionsDirty) IndexPictures();
        DrawEquationMarkers(drawingContext, viewport);
        DrawControlMarkers(drawingContext, viewport);
        if (_positions.Count == 0)
        {
            _crops.Clear();
            return;
        }
        if (_frameSize != RenderSize || _frameRegion.IsEmpty || _frameRegion.Top > viewport.Top || _frameRegion.Bottom < viewport.Bottom)
            PlacePictures(viewport);

        int selectionStart = Selection.IsEmpty ? -1 : Selection.Start.DocumentOffset;
        int selectionEnd = selectionStart < 0 ? -1 : Selection.End.DocumentOffset;
        drawingContext.PushClip(new RectangleGeometry(viewport));
        try
        {
            foreach (var frame in _frames)
            {
                if (!frame.Bounds.IntersectsWith(viewport)) continue;
                DrawPicture(drawingContext, frame, frame.Offset >= selectionStart && frame.Offset < selectionEnd);
            }
        }
        finally { drawingContext.Pop(); }
    }

    private void IndexPictures()
    {
        _positions.Clear();
        _equationPositions.Clear();
        _controlPositions.Clear();
        _frames.Clear();
        _positionsDirty = false;
        _frameRegion = Rect.Empty;
        int offset = 0;
        foreach (var block in Document.Blocks)
        {
            if (block is not Paragraph paragraph) continue;
            foreach (var inline in WordEditor.LeafInlines(paragraph.Inlines))
            {
                if (inline is Run run)
                {
                    if (WordEditor.ProjectedContentControl(run) is { Picture: null } control && run.Text.IndexOf(TextContentControl.Anchor) is >= 0 and var field)
                        _controlPositions.Add((run, field, offset + field, control));
                    if (WordEditor.ProjectedEquation(run) is { } equation && run.Text.IndexOf(TextEquation.Anchor) is >= 0 and var math)
                        _equationPositions.Add((run, math, offset + math, equation));
                    if (WordEditor.ProjectedPicture(run) is { } picture)
                    {
                        int marker = run.Text.IndexOf(WordEditor.PictureReplacement);
                        if (marker >= 0) _positions.Add(new(run, marker, offset + marker, picture));
                    }
                    offset += run.Text.Length;
                }
                else if (inline is LineBreak) offset++;
            }
            offset++; // FlowDocument positions include one paragraph break.
        }
    }

    private void PlacePictures(Rect viewport)
    {
        _frameSize = RenderSize;
        // Find a band of text in one pass; native character bounds are queried only
        // for pictures near the viewport and reused across caret blinks and small scrolls.
        double top = Math.Max(0, viewport.Top - viewport.Height / 2);
        double bottom = Math.Min(RenderSize.Height, viewport.Bottom + viewport.Height / 2);
        _frameRegion = new Rect(0, top, RenderSize.Width, bottom - top);
        int start = LineOffset(top, last: false) ?? 0;
        int end = LineOffset(bottom, last: true) ?? int.MaxValue;
        if (start > end) (start, end) = (end, start);
        _frames.Clear();
        for (int index = LowerBound(start); index < _positions.Count && _positions[index].Offset <= end; index++)
        {
            var entry = _positions[index];
            // ContentStart points at the exact run even when its predecessor ends
            // at the same document offset.
            var pointer = entry.Index == 0 ? entry.Run.ContentStart : entry.Run.ContentStart.GetPositionAtOffset(entry.Index);
            if (pointer is null) continue;
            var slot = pointer.GetCharacterRect(LogicalDirection.Forward);
            var bounds = PictureBounds(slot, entry.Picture, out var layout);
            if (!bounds.IsEmpty && bounds.IntersectsWith(_frameRegion))
                _frames.Add(new(entry.Offset, entry.Picture, slot, bounds, layout));
        }
        if (_crops.Count > 0)
        {
            var active = _frames.Select(frame => frame.Picture.Id).ToHashSet();
            foreach (var id in _crops.Keys.Where(id => !active.Contains(id)).ToArray()) _crops.Remove(id);
        }
    }

    private int? LineOffset(double y, bool last)
    {
        y = Math.Clamp(y, 0, Math.Max(0, RenderSize.Height - 1));
        var left = GetPositionFromPoint(new Point(0, y), snapToText: true)?.DocumentOffset;
        var right = GetPositionFromPoint(new Point(Math.Max(0, RenderSize.Width - 1), y), snapToText: true)?.DocumentOffset;
        if (left is { } first && right is { } second) return last ? Math.Max(first, second) : Math.Min(first, second);
        return left ?? right;
    }

    private int LowerBound(int offset)
    {
        int lo = 0, hi = _positions.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (_positions[mid].Offset < offset) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private void DrawPicture(DrawingContext context, PictureFrame frame, bool selected)
    {
        var picture = frame.Picture;
        var slot = frame.Slot;
        if (_images.Get(picture.AssetId) is not { } bitmap)
        {
            var icon = new FormattedText(WordEditor.PictureReplacement.ToString(), ObjectFontFamily, Math.Min(15, slot.Height - 2))
            {
                Foreground = PictureAccent()
            };
            context.DrawText(icon, new Point(slot.Left + 1, slot.Top + 1));
            return;
        }

        var boundary = frame.Bounds;
        double imageWidth = frame.Layout.ImageWidth * DipsPerPoint, imageHeight = frame.Layout.ImageHeight * DipsPerPoint;
        double midX = boundary.Left + boundary.Width / 2, midY = boundary.Top + boundary.Height / 2;
        var imageBounds = new Rect(midX - imageWidth / 2, midY - imageHeight / 2, imageWidth, imageHeight);
        var rotation = picture.Rotation % 360;
        context.PushClip(new RectangleGeometry(slot));
        try
        {
            if (rotation != 0) context.PushTransform(new RotateTransform(rotation, midX, midY));
            try
            {
                context.DrawImage(CropPicture(picture, bitmap), imageBounds, BitmapScalingMode.HighQuality);
            }
            finally { if (rotation != 0) context.Pop(); }
            if (selected || picture.Anchor is not null)
            {
                // The Vulkan rectangle stroke can cover a narrow frame's bitmap.
                var pen = new Pen(PictureAccent(), selected ? 1.5 : .6);
                context.DrawLine(pen, boundary.TopLeft, boundary.TopRight);
                context.DrawLine(pen, boundary.TopRight, boundary.BottomRight);
                context.DrawLine(pen, boundary.BottomRight, boundary.BottomLeft);
                context.DrawLine(pen, boundary.BottomLeft, boundary.TopLeft);
            }
        }
        finally { context.Pop(); }
    }

    private BitmapSource CropPicture(TextPicture picture, BitmapSource source)
    {
        if (picture.Crop is not { IsValid: true } crop)
        {
            _crops.Remove(picture.Id);
            return source;
        }
        if (_crops.TryGetValue(picture.Id, out var cached) && cached.Source == source && cached.Crop == crop)
            return cached.Bitmap;
        int x = (int)Math.Floor(crop.Left * source.PixelWidth), y = (int)Math.Floor(crop.Top * source.PixelHeight);
        int right = (int)Math.Ceiling((1 - crop.Right) * source.PixelWidth);
        int bottom = (int)Math.Ceiling((1 - crop.Bottom) * source.PixelHeight);
        var bitmap = new CroppedBitmap(source, new Int32Rect(x, y, right - x, bottom - y));
        _crops[picture.Id] = new(source, crop, bitmap);
        return bitmap;
    }

    internal Rect VisibleViewport()
    {
        var bounds = new Rect(RenderSize);
        if (_scroll is not { } scroll || scroll.ViewportWidth <= 0 || scroll.ViewportHeight <= 0 ||
            scroll.TransformToVisual(this) is not { } transform)
            return bounds;
        var viewport = transform.TransformBounds(new Rect(scroll.BorderThickness.Left, scroll.BorderThickness.Top,
            scroll.ViewportWidth, scroll.ViewportHeight));
        return Rect.Intersect(bounds, viewport);
    }

    private void BringCaretIntoView(object sender, RequestBringIntoViewEventArgs args)
    {
        if (TableParagraphId is null || !ReferenceEquals(args.TargetObject, this) || args.TargetRect != new Rect(RenderSize)) return;
        args.Handled = true;
        if (CaretPosition?.GetCharacterRect(LogicalDirection.Forward) is { IsEmpty: false } caret && !VisibleViewport().IntersectsWith(caret))
            BringIntoView(caret);
    }

    private void BindScrollViewer()
    {
        for (var item = VisualTreeHelper.GetParent(this); item is not null; item = VisualTreeHelper.GetParent(item))
        {
            if (item is not ScrollViewer scroll) continue;
            SetScrollViewer(scroll);
            break;
        }
        InvalidateVisual();
    }

    private void SetScrollViewer(ScrollViewer? scroll)
    {
        if (ReferenceEquals(_scroll, scroll)) return;
        if (_scroll is not null) _scroll.ScrollChanged -= ScrollChanged;
        _scroll = scroll;
        if (_scroll is not null) _scroll.ScrollChanged += ScrollChanged;
    }

    private void ScrollChanged(object sender, ScrollChangedEventArgs e) => InvalidateVisual();

    private Brush PictureAccent() => TryFindResource("Works.Accent") as Brush ?? UiState.Brush("#226349");

    private Rect PictureBounds(Rect slot, TextPicture picture, out TextPictureLayout layout)
    {
        layout = default;
        if (slot.IsEmpty || slot.Width <= 2 || slot.Height <= 2) return Rect.Empty;
        var (width, height) = PreviewLimits(picture);
        layout = picture.Layout(Math.Min(width, slot.Width - 2) / DipsPerPoint, Math.Min(height, slot.Height - 2) / DipsPerPoint);
        double imageHeight = layout.Height * DipsPerPoint;
        double top = Math.Clamp(slot.Height * ObjectFont.BaselineFraction - imageHeight,
            1, Math.Max(1, slot.Height - imageHeight - 1));
        return new Rect(slot.Left + 1, slot.Top + top, layout.Width * DipsPerPoint, imageHeight);
    }

    private static (double Width, double Height) PreviewLimits(TextPicture picture) =>
        picture.Anchor is null ? (220, 160) : (78, 52);

    private readonly record struct PicturePosition(Run Run, int Index, int Offset, TextPicture Picture);
    private readonly record struct PictureFrame(int Offset, TextPicture Picture, Rect Slot, Rect Bounds, TextPictureLayout Layout);
    private readonly record struct PictureCrop(BitmapSource Source, ImageCrop Crop, CroppedBitmap Bitmap);
}
