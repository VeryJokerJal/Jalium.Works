using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Word;

/// <summary>Renders document objects at the Word editor's text positions.</summary>
public sealed partial class WordTextCanvas : RichTextBox
{
    private const double DipsPerPoint = 96d / 72d;
    internal const string DefaultObjectFont = "Segoe UI Symbol";
    private static readonly string[] ObjectFonts =
        [DefaultObjectFont, "monospace", "DejaVu Sans Mono", "Liberation Mono", "Menlo", "Courier New"];
    private readonly RasterImageStore _images;
    /// <summary>Decoded pictures and picture bullets for this continuous editing surface.</summary>
    public IRasterImageCache ImageCache => _images;
    private readonly Dictionary<(Guid Asset, PictureColorAdjustments Colors), SvgArtwork?> _vectorArtwork = [];
    private readonly Dictionary<(BitmapSource Source, PictureColorAdjustments Colors), BitmapSource> _coloredBitmaps = [];
    private readonly List<PicturePosition> _positions = [];
    private readonly List<PictureFrame> _frames = [];
    private readonly Dictionary<Guid, PictureCrop> _crops = [];
    private IReadOnlyDictionary<Guid, RasterAsset>? _assets;
    private ScrollViewer? _scroll;
    private Rect _frameRegion = Rect.Empty;
    private Size _frameSize;
    private bool _positionsDirty = true;
    private bool _hasPictureSlots;
    private (string Family, double AdvancePerEm)? _objectFont;

    internal string ObjectFontFamily => ObjectFont.Family;

    private (string Family, double AdvancePerEm) ObjectFont => _objectFont ??= MeasureObjectFont();

    private static (string Family, double AdvancePerEm) MeasureObjectFont()
    {
        // Some fonts, including the Linux sans-serif fallback, give U+FFFC no advance.
        // Keep U+FFFC as the editable object position and use a face with a measurable advance.
        const double sampleSize = 32;
        foreach (string family in ObjectFonts)
        {
            var sample = new FormattedText(WordEditor.PictureReplacement.ToString(), family, sampleSize);
            if (TextMeasurement.MeasureText(sample) && sample.Width is > 8 and < 64)
                return (family, sample.Width / sampleSize);
        }

        return OperatingSystem.IsWindows() ? (DefaultObjectFont, .9) : ("monospace", .6);
    }

    private bool _needsDocumentMeasure = true;
    private double _minimumDocumentHeight;
    private Size _documentMeasureConstraint;
    private Size _documentDesiredSize;
    private Size _documentViewport;

    internal void SetMinimumDocumentHeight(double height)
    {
        if (_minimumDocumentHeight == height) return;
        _minimumDocumentHeight = height;
        _needsDocumentMeasure = true;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _documentViewport = availableSize;
        if (double.IsFinite(availableSize.Height) || !_hasPictureSlots)
            return base.MeasureOverride(availableSize);

        // The outer ScrollViewer measures the paper without a height limit.
        // Once we know its natural height, reuse that viewport during arrange.
        if (_needsDocumentMeasure || _documentMeasureConstraint != availableSize)
        {
            _needsDocumentMeasure = false;
            _documentMeasureConstraint = availableSize;
            _documentDesiredSize = base.MeasureOverride(availableSize);
        }

        _documentViewport = new Size(availableSize.Width, Math.Max(_minimumDocumentHeight, _documentDesiredSize.Height));
        var measured = base.MeasureOverride(_documentViewport);
        return new Size(Math.Max(measured.Width, _documentDesiredSize.Width), _documentViewport.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = Math.Abs(finalSize.Width - _documentViewport.Width) < .000001 ? _documentViewport.Width : finalSize.Width;
        double height = Math.Abs(finalSize.Height - _documentViewport.Height) < .000001 ? _documentViewport.Height : finalSize.Height;
        return base.ArrangeOverride(new Size(width, height));
    }

    public WordTextCanvas()
    {
        _images = new(ReleaseDerivedImages);
        TextChanged += (_, _) => { InvalidatePictures(); RequestTabLayout(); };
        RequestBringIntoView += BringCaretIntoView;
        Loaded += (_, _) => { BindScrollViewer(); RequestInlineTableLayout(); RequestTabLayout(); };
        SizeChanged += (_, args) =>
        {
            _inlineTableTops.Clear();
            if (args.WidthChanged) { RequestInlineTableLayout(); RequestTabLayout(); }
        };
        Unloaded += (_, _) =>
        {
            SetScrollViewer(null);
            ReleaseInlineTables();
            _images.Dispose();
            _vectorArtwork.Clear();
            _coloredBitmaps.Clear();
            ClearEquationPreviews();
            _crops.Clear();
            if (_assets is not null) _images.Update(_assets);
            _frameRegion = Rect.Empty;
        };
    }

    internal void SetPictureAssets(IReadOnlyDictionary<Guid, RasterAsset>? assets, bool hasUncachedPictures = false)
    {
        bool hasSlots = assets?.Count > 0 || hasUncachedPictures;
        if (ReferenceEquals(_assets, assets) && _hasPictureSlots == hasSlots) return;
        bool layoutChanged = _hasPictureSlots != hasSlots;
        _hasPictureSlots = hasSlots;
        _assets = assets;
        _coloredBitmaps.Clear();
        _crops.Clear();
        if (assets is null)
        {
            _images.Dispose();
            _vectorArtwork.Clear();
        }
        else _images.Update(assets);
        InvalidatePictures();
        if (layoutChanged) InvalidateMeasure();
    }

    internal void InvalidatePictures()
    {
        _needsDocumentMeasure = true;
        _inlineTableTops.Clear();
        _positionsDirty = true;
        _frameRegion = Rect.Empty;
        InvalidateVisual();
    }

    internal bool HasPictureAsset(Guid assetId) => _assets?.ContainsKey(assetId) == true;

    internal BitmapSource? GetListPicture(Guid assetId) => _images.Get(assetId);

    internal static InlineUIContainer CreatePictureSlot(TextPicture picture, double availableWidth)
    {
        var (width, height) = PreviewLimits(picture);
        var layout = picture.Layout(Math.Min(width, Math.Max(1, availableWidth * .8)) / DipsPerPoint, height / DipsPerPoint);
        // The document arranges this slot. The canvas paints its image, crop and selection.
        return new InlineUIContainer(new Border
        {
            Width = layout.Width * DipsPerPoint + 2,
            Height = layout.Height * DipsPerPoint + 2,
            IsHitTestVisible = false
        });
    }

    internal InlineUIContainer? PictureAt(Point position)
    {
        if (_positionsDirty) return null;
        foreach (var frame in _frames)
            if (frame.Bounds.Contains(position)) return frame.Marker;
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
        if (_tabParagraphs.Count != 0) DrawParagraphTabs(drawingContext);
        bool hasMarkers = _hasEquations || _hasControls || _hasPictureSlots;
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
                    offset += run.Text.Length;
                }
                else if (inline is InlineUIContainer marker)
                {
                    if (WordEditor.ProjectedPicture(marker) is { } picture)
                        _positions.Add(new(marker, offset, picture));
                    offset++;
                }
                else if (inline is LineBreak) offset++;
            }
            offset++; // FlowDocument positions include one paragraph break.
        }
    }

    private void PlacePictures(Rect viewport)
    {
        _frameSize = RenderSize;
        // Keep the arranged objects in a band around the viewport.
        double top = Math.Max(0, viewport.Top - viewport.Height / 2);
        double bottom = Math.Min(RenderSize.Height, viewport.Bottom + viewport.Height / 2);
        _frameRegion = new Rect(0, top, RenderSize.Width, bottom - top);
        _frames.Clear();
        foreach (var entry in _positions)
        {
            if (entry.Marker.Child is not { IsArrangeValid: true, VisualParent: not null } child) continue;
            var slot = new Rect(child.TranslatePoint(default, this), child.RenderSize);
            if (!slot.IntersectsWith(_frameRegion)) continue;
            var bounds = PictureBounds(slot, entry.Picture, out var layout);
            if (!bounds.IsEmpty) _frames.Add(new(entry.Marker, entry.Offset, entry.Picture, slot, bounds, layout));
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

    private void DrawPicture(DrawingContext context, PictureFrame frame, bool selected)
    {
        var picture = frame.Picture;
        var slot = frame.Slot;
        var colors = picture.ColorAdjustments.GetValueOrDefault();
        var vector = picture.Svg is { } svg ? PictureArtwork(svg, colors) : null;
        var bitmap = _images.Get(picture.AssetId);
        if (vector is null && bitmap is null)
        {
            if (picture.LinkTarget is not null || picture.Svg is not null)
            {
                DrawPicturePlaceholder(context, frame, selected);
                return;
            }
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
                double opacity = picture.Opacity ?? 1;
                bool painted = vector?.Draw(context, imageBounds, picture.Crop, opacity) == true;
                if (!painted && bitmap is not null && opacity > 0)
                {
                    if (opacity < 1) context.PushOpacity(opacity);
                    try
                    {
                        bool retain = _images.Retains(picture.AssetId);
                        context.DrawImage(CropPicture(picture, ColorizeBitmap(bitmap, colors, retain), retain), imageBounds, BitmapScalingMode.HighQuality);
                    }
                    finally { if (opacity < 1) context.Pop(); }
                }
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

    private SvgArtwork? PictureArtwork(SvgImageAsset svg, PictureColorAdjustments colors)
    {
        var key = (svg.ContentId, colors);
        if (_vectorArtwork.TryGetValue(key, out var artwork)) return artwork;
        if (_vectorArtwork.Count >= 16) _vectorArtwork.Clear();
        var drawing = colors.IsIdentity ? svg.Drawing : new PictureColorTransform(colors).Apply(svg.Drawing);
        return _vectorArtwork[key] = SvgArtwork.Prepare(drawing);
    }

    private void ReleaseDerivedImages(BitmapImage source)
    {
        foreach (var key in _coloredBitmaps.Keys.Where(key => key.Source == source).ToArray())
        {
            if (_coloredBitmaps.Remove(key, out var variant)) RemoveCrops(variant);
        }
        RemoveCrops(source);
    }

    private void RemoveCrops(BitmapSource source)
    {
        foreach (var key in _crops.Where(item => item.Value.Source == source).Select(item => item.Key).ToArray())
            _crops.Remove(key);
    }

    private BitmapSource ColorizeBitmap(BitmapSource source, PictureColorAdjustments colors, bool retain)
    {
        if (colors.IsIdentity) return source;
        var key = (source, colors);
        if (_coloredBitmaps.TryGetValue(key, out var colored)) return colored;
        var bgra = source.Format == PixelFormat.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormat.Bgra32, null, 0);
        int width = bgra.PixelWidth, height = bgra.PixelHeight, stride = width * 4;
        var pixels = new byte[checked(stride * height)];
        bgra.CopyPixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
        new PictureColorTransform(colors).Apply(pixels, blueFirst: true);
        colored = BitmapSource.Create(width, height, bgra.DpiX, bgra.DpiY, PixelFormat.Bgra32, null, pixels, stride);
        if (!retain) return colored;
        if (_coloredBitmaps.Count >= 4)
        {
            foreach (var old in _coloredBitmaps.Values) RemoveCrops(old);
            _coloredBitmaps.Clear();
        }
        return _coloredBitmaps[key] = colored;
    }

    private void DrawPicturePlaceholder(DrawingContext context, PictureFrame frame, bool selected)
    {
        var boundary = frame.Bounds;
        var ink = PictureAccent();
        var paper = TryFindResource("Works.Paper") as Brush ?? UiState.Brush("#F3F6F4");
        context.PushClip(new RectangleGeometry(frame.Slot));
        try
        {
            context.DrawRectangle(paper, null, boundary);
            var line = new Pen(ink, selected ? 1.5 : .8);
            context.DrawLine(line, boundary.TopLeft, boundary.TopRight);
            context.DrawLine(line, boundary.TopRight, boundary.BottomRight);
            context.DrawLine(line, boundary.BottomRight, boundary.BottomLeft);
            context.DrawLine(line, boundary.BottomLeft, boundary.TopLeft);
            if (boundary.Width < 28 || boundary.Height < 22) return;

            const double inset = 7;
            context.PushClip(new RectangleGeometry(boundary));
            try
            {
                string description = frame.Picture.LinkTarget is not null ? "链接图片 · 无预览" : "SVG · 无预览";
                var title = new FormattedText(description, "Segoe UI", 11)
                {
                    Foreground = ink, MaxTextWidth = boundary.Width - 2 * inset, Trimming = TextTrimming.CharacterEllipsis
                };
                context.DrawText(title, new Point(boundary.Left + inset, boundary.Top + 5));
                if (boundary.Height >= 41 && !string.IsNullOrWhiteSpace(frame.Picture.AlternateText))
                {
                    var label = new FormattedText(frame.Picture.AlternateText, "Segoe UI", 11)
                    {
                        Foreground = ink, MaxTextWidth = boundary.Width - 2 * inset, Trimming = TextTrimming.CharacterEllipsis
                    };
                    context.DrawText(label, new Point(boundary.Left + inset, boundary.Top + 22));
                }
            }
            finally { context.Pop(); }
        }
        finally { context.Pop(); }
    }

    private BitmapSource CropPicture(TextPicture picture, BitmapSource source, bool retain)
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
        if (retain) _crops[picture.Id] = new(source, crop, bitmap);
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
        return new Rect(slot.Left + 1, slot.Top + 1, layout.Width * DipsPerPoint, imageHeight);
    }

    private static (double Width, double Height) PreviewLimits(TextPicture picture) =>
        picture.Anchor is null ? (220, 160) : (78, 52);

    private readonly record struct PicturePosition(InlineUIContainer Marker, int Offset, TextPicture Picture);
    private readonly record struct PictureFrame(InlineUIContainer Marker, int Offset, TextPicture Picture, Rect Slot, Rect Bounds, TextPictureLayout Layout);
    private readonly record struct PictureCrop(BitmapSource Source, ImageCrop Crop, CroppedBitmap Bitmap);
}
