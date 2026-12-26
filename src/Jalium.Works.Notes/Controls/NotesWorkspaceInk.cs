using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Ink;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Notes;

public sealed partial class NotesWorkspace
{
    private sealed record ProjectedStroke(Stroke Visual, NotesBounds Bounds, NotesStroke Model);

    private readonly Dictionary<NotesStrokeReference, ProjectedStroke> _projectedInk = [];
    private readonly Dictionary<Stroke, NotesStrokeReference> _inkReferences = [];
    private readonly List<Point> _lasso = [];
    private InkCanvas? _inkCanvas;
    private FrameworkElement? _inkViewport;
    private NotesLassoPreview? _lassoPreview;
    private Guid? _inkPage;
    private double _inkZoom;
    private Rect _inkView;
    private Rect _renderedInkView;
    private bool _mutatingInk;
    private bool _inkRefreshQueued;
    private bool _inkRebuild;
    private bool _recognizing;
    private ImmutableArray<NotesObject> _inkItems = [];

    public static readonly DependencyProperty InkRecognizerProperty = DependencyProperty.Register(nameof(InkRecognizer),
        typeof(INotesInkRecognizer), typeof(NotesWorkspace), new PropertyMetadata(null, (sender, _) =>
            ((NotesWorkspace)sender)._state.RefreshRecognition()));

    public INotesInkRecognizer? InkRecognizer
    {
        get => (INotesInkRecognizer?)GetValue(InkRecognizerProperty);
        set => SetValue(InkRecognizerProperty, value);
    }

    private void ConnectInk()
    {
        _inkCanvas = GetTemplateChild("PART_InkCanvas") as InkCanvas;
        _inkViewport = GetTemplateChild("PART_InkViewport") as FrameworkElement;
        _lassoPreview = GetTemplateChild("PART_LassoPreview") as NotesLassoPreview;
        if (_inkCanvas is not { } canvas) return;
        if (_scroll is not null) _scroll.ScrollChanged += OnInkScroll;
        canvas.StrokeCollected += OnInkCollected;
        canvas.StrokeErasing += OnInkErasing;
        canvas.SelectionMoved += OnInkTransformed;
        canvas.SelectionResized += OnInkTransformed;
        canvas.SelectionChanged += OnInkSelectionChanged;
        canvas.PreviewMouseDown += StartLasso;
        canvas.PreviewMouseMove += UpdateLasso;
        canvas.PreviewMouseUp += FinishLasso;
        canvas.LostMouseCapture += LostLassoCapture;
        PreviewKeyDown += CancelLasso;
        SyncInkMode();
        SyncInkViewport();
        _state.RequeryInk();
    }

    private void DisconnectInk()
    {
        if (_inkCanvas is not { } canvas) return;
        if (_scroll is not null) _scroll.ScrollChanged -= OnInkScroll;
        ClearLasso(canvas);
        canvas.StrokeCollected -= OnInkCollected;
        canvas.StrokeErasing -= OnInkErasing;
        canvas.SelectionMoved -= OnInkTransformed;
        canvas.SelectionResized -= OnInkTransformed;
        canvas.SelectionChanged -= OnInkSelectionChanged;
        canvas.PreviewMouseDown -= StartLasso;
        canvas.PreviewMouseMove -= UpdateLasso;
        canvas.PreviewMouseUp -= FinishLasso;
        canvas.LostMouseCapture -= LostLassoCapture;
        PreviewKeyDown -= CancelLasso;
        _inkCanvas = null;
        _inkViewport = null;
        _lassoPreview = null;
        _inkItems = [];
        _inkPage = null;
        _inkZoom = 0;
        _inkView = _renderedInkView = default;
        _projectedInk.Clear();
        _inkReferences.Clear();
    }

    private void OnInkScroll(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, _scroll)) SyncInkViewport();
    }

    private void SyncInkViewport()
    {
        if (_scroll is not { } scroll || _inkViewport is not { } viewport) return;
        var view = new Rect(scroll.HorizontalOffset, scroll.VerticalOffset, scroll.ViewportWidth, scroll.ViewportHeight);
        if (_inkView == view) return;
        _inkView = view;
        Canvas.SetLeft(viewport, view.X);
        Canvas.SetTop(viewport, view.Y);
        viewport.Width = view.Width;
        viewport.Height = view.Height;
        SyncInk();
    }

    private void SyncInkMode()
    {
        if (_inkCanvas is not { } canvas) return;
        var mode = _state.InkMode;
        if (canvas.EditingMode == InkCanvasEditingMode.Select && mode != InkCanvasEditingMode.Select)
            canvas.Select(new StrokeCollection());
        ClearLasso(canvas);
        canvas.EditingMode = mode;
        canvas.EditingModeInverted = mode == InkCanvasEditingMode.None ? mode : InkCanvasEditingMode.EraseByStroke;
        canvas.IsHitTestVisible = mode != InkCanvasEditingMode.None;
        canvas.DefaultDrawingAttributes = new DrawingAttributes
        {
            Color = Color.FromRgb(54, 125, 96),
            Width = 3.5 * _state.Zoom,
            Height = 3.5 * _state.Zoom,
            FitToCurve = true
        };
    }

    private void SyncInk()
    {
        if (_mutatingInk || _disposed || _inkCanvas is not { } canvas) return;
        double zoom = _state.Zoom;
        bool samePage = _inkPage == _state.InkPage;
        bool sameZoom = _inkZoom == zoom;
        bool sameView = _renderedInkView == _inkView;
        if (!_inkRebuild && samePage && sameZoom && sameView && _inkItems.SequenceEqual(_state.InkItems)) return;

        var keepSelected = samePage ? SelectedInk().ToHashSet() : [];
        var items = _state.InkItems;
        var current = new HashSet<NotesStrokeReference>();
        var visuals = new List<Stroke>();
        foreach (var item in items)
        {
            if (_inkViewport is not null && !IsInkVisible(item, zoom)) continue;
            foreach (var model in ((NotesInk)item.Content).Strokes)
            {
                var key = new NotesStrokeReference(item.Id, model.Id);
                current.Add(key);
                if (!samePage || !sameZoom || !sameView || _inkRebuild || !_projectedInk.TryGetValue(key, out var projection) ||
                    projection.Model != model || projection.Bounds != item.Bounds)
                {
                    double width = model.Width * zoom;
                    var points = new StylusPointCollection(model.Points.Select(point => new StylusPoint(
                        (point.X + item.Bounds.X) * zoom - _inkView.X,
                        (point.Y + item.Bounds.Y) * zoom - _inkView.Y, point.Pressure)));
                    var visual = new Stroke(points, new DrawingAttributes
                    {
                        Color = UiState.Brush(model.Color).Color, Width = width, Height = width, FitToCurve = true
                    });
                    projection = new(visual, item.Bounds, model);
                    _projectedInk[key] = projection;
                }
                visuals.Add(projection.Visual);
            }
        }
        foreach (var key in _projectedInk.Keys.Where(key => !current.Contains(key)).ToArray()) _projectedInk.Remove(key);
        _inkReferences.Clear();
        foreach (var (key, projection) in _projectedInk) _inkReferences.Add(projection.Visual, key);

        if (!canvas.Strokes.SequenceEqual(visuals))
        {
            canvas.Strokes = new StrokeCollection(visuals);
            if (canvas.EditingMode == InkCanvasEditingMode.Select)
                canvas.Select(new StrokeCollection(visuals.Where(visual => keepSelected.Contains(_inkReferences[visual]))));
        }
        if (!samePage) ClearLasso(canvas);
        if (!sameZoom) SyncInkMode();
        _inkItems = items;
        _inkPage = _state.InkPage;
        _inkZoom = zoom;
        _renderedInkView = _inkView;
        _inkRebuild = false;
        _state.RefreshRecognition();
    }

    private bool IsInkVisible(NotesObject item, double zoom)
    {
        if (_inkView.Width <= 0 || _inkView.Height <= 0) return false;
        var bounds = item.Bounds;
        // Older SDK-created ink objects may have stroke centers at the object edge.
        double edge = 128 * zoom;
        return bounds.X * zoom - edge < _inkView.Right && (bounds.X + bounds.Width) * zoom + edge > _inkView.Left &&
            bounds.Y * zoom - edge < _inkView.Bottom && (bounds.Y + bounds.Height) * zoom + edge > _inkView.Top;
    }

    private bool CommitInk(NotesEdit[] edits)
    {
        _mutatingInk = true;
        try
        {
            bool committed = _state.CollectAndCommit(edits);
            _inkRebuild |= !committed;
            return committed;
        }
        finally
        {
            _mutatingInk = false;
            if (!_inkRefreshQueued)
            {
                _inkRefreshQueued = true;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    _inkRefreshQueued = false;
                    SyncInk();
                });
            }
        }
    }

    private void OnInkCollected(object sender, InkCanvasStrokeCollectedEventArgs e)
    {
        if (_state.InkPage is not { } page || _state.Session is not { } session) return;
        Guid objectId = Guid.NewGuid();
        var attributes = e.Stroke.DrawingAttributes;
        var color = attributes.Color;
        var model = new NotesStroke(Guid.NewGuid(), $"#{color.R:X2}{color.G:X2}{color.B:X2}",
            attributes.Width / _state.Zoom, ReadPoints(e.Stroke));
        if (!CommitInk([new AddNotesInkStroke(objectId, page, model)])) return;
        var item = session.Snapshot.Objects.First(value => value.Id == objectId);
        var stroke = ((NotesInk)item.Content).Strokes[0];
        var reference = new NotesStrokeReference(item.Id, stroke.Id);
        // A long or edge-clamped input will be redrawn using the exact persisted samples.
        if (e.Stroke.StylusPoints.Count == model.Points.Length && e.Stroke.StylusPoints.All(point =>
                InPage((point.X + _inkView.X) / _state.Zoom) && InPage((point.Y + _inkView.Y) / _state.Zoom)))
        {
            _projectedInk[reference] = new(e.Stroke, item.Bounds, stroke);
            _inkReferences[e.Stroke] = reference;
        }
    }

    private void OnInkErasing(object sender, InkCanvasStrokeErasingEventArgs e)
    {
        e.Cancel = !_inkReferences.TryGetValue(e.Stroke, out var reference) ||
            !CommitInk([new EraseNotesStrokes(reference.ObjectId, [reference.StrokeId])]);
    }

    private void OnInkTransformed(object? sender, EventArgs e)
    {
        if (_inkCanvas is not { } canvas) return;
        var changes = canvas.GetSelectedStrokes().Where(_inkReferences.ContainsKey).Select(visual =>
        {
            var reference = _inkReferences[visual];
            return (reference.ObjectId, Stroke: _projectedInk[reference].Model with { Points = ReadPoints(visual, clamp: false) });
        });
        NotesEdit[] edits = [.. changes.GroupBy(change => change.ObjectId)
            .Select(group => new TransformNotesStrokes(group.Key, [.. group.Select(change => change.Stroke)]))];
        if (edits.Length != 0) CommitInk(edits);
    }

    private ImmutableArray<NotesInkPoint> ReadPoints(Stroke stroke, bool clamp = true)
    {
        var source = stroke.StylusPoints;
        int count = Math.Min(source.Count, 4096);
        var result = ImmutableArray.CreateBuilder<NotesInkPoint>(count);
        for (int index = 0; index < count; index++)
        {
            int sample = count == 1 ? 0 : (int)((long)index * (source.Count - 1) / (count - 1));
            var point = source[sample];
            double x = (point.X + _inkView.X) / _state.Zoom, y = (point.Y + _inkView.Y) / _state.Zoom;
            result.Add(new(clamp ? Math.Clamp(x, 0, NotesValidation.CoordinateLimit) : x,
                clamp ? Math.Clamp(y, 0, NotesValidation.CoordinateLimit) : y, point.PressureFactor));
        }
        return result.MoveToImmutable();
    }

    private static bool InPage(double coordinate) => coordinate is >= 0 and <= NotesValidation.CoordinateLimit;

    private void StartLasso(object sender, MouseButtonEventArgs e)
    {
        if (_inkCanvas is not { EditingMode: InkCanvasEditingMode.Select } canvas || e.ChangedButton != MouseButton.Left) return;
        Point point = e.GetPosition(canvas);
        if (canvas.HitTestSelection(point) != InkCanvasSelectionHitResult.None || canvas.Strokes.HitTest(point, 6).Count != 0)
            return;
        if (!canvas.CaptureMouse()) return;
        canvas.Focus();
        canvas.Select(new StrokeCollection());
        _lasso.Add(point);
        _lassoPreview?.ShowPoints(_lasso);
        e.Handled = true;
    }

    private void UpdateLasso(object sender, MouseEventArgs e)
    {
        if (_lasso.Count == 0 || _inkCanvas is not { } canvas) return;
        var point = e.GetPosition(canvas);
        var last = _lasso[^1];
        if (_lasso.Count < 2048 && Math.Abs(point.X - last.X) + Math.Abs(point.Y - last.Y) >= 2)
        {
            _lasso.Add(point);
            _lassoPreview?.ShowPoints(_lasso);
        }
        e.Handled = true;
    }

    private void FinishLasso(object sender, MouseButtonEventArgs e)
    {
        if (_lasso.Count == 0 || _inkCanvas is not { } canvas || e.ChangedButton != MouseButton.Left) return;
        if (_lasso.Count >= 3)
        {
            _lasso.Add(e.GetPosition(canvas));
            canvas.Select(canvas.Strokes.HitTest(_lasso, 80));
        }
        ClearLasso(canvas);
        e.Handled = true;
    }

    private void LostLassoCapture(object sender, MouseEventArgs e)
    {
        _lasso.Clear();
        _lassoPreview?.ShowPoints(null);
    }

    private void CancelLasso(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _inkCanvas is not { EditingMode: InkCanvasEditingMode.Select } canvas) return;
        if (_lasso.Count == 0 && canvas.GetSelectedStrokes().Count == 0) return;
        ClearLasso(canvas);
        canvas.Select(new StrokeCollection());
        e.Handled = true;
    }

    private void ClearLasso(InkCanvas canvas)
    {
        if (_lasso.Count == 0) return;
        _lasso.Clear();
        _lassoPreview?.ShowPoints(null);
        if (canvas.IsMouseCaptured) canvas.ReleaseMouseCapture();
    }

    private void OnInkSelectionChanged(object? sender, EventArgs e) => _state.RefreshRecognition();

    private ImmutableArray<NotesStrokeReference> SelectedInk() => _inkCanvas is not { } canvas ? [] :
        [.. canvas.GetSelectedStrokes().Where(_inkReferences.ContainsKey).Select(stroke => _inkReferences[stroke])];

    private bool CanRecognize() => !_recognizing && InkRecognizer is not null && _state.InkPage is not null &&
        _state.InkMode == InkCanvasEditingMode.Select && !SelectedInk().IsEmpty;

    private async Task RecognizeAsync(NotesInkRecognitionKind kind)
    {
        if (InkRecognizer is not { } recognizer || _state.Session?.Snapshot is not { } snapshot || _state.InkPage is not { } page)
            return;
        _recognizing = true;
        _state.Recognition = null;
        _state.RefreshRecognition();
        _state.Status = "正在识别墨迹…";
        var token = _lifetime.Token;
        try
        {
            string language = CultureInfo.CurrentUICulture.Name;
            var result = await NotesSdk.RecognizeInkAsync(snapshot, page, SelectedInk(), kind,
                string.IsNullOrEmpty(language) ? "zh-CN" : language, recognizer, token);
            if (!_disposed && !_state.ShowRecognition(result)) _state.Status = "识别结束，请检查当前选区。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (!_disposed) _state.Status = error.Message; }
        finally
        {
            _recognizing = false;
            if (!_disposed) _state.RefreshRecognition();
        }
    }

    private sealed partial class WorkspaceState
    {
        private ImmutableArray<NotesObject> _ink = [];
        private NotesInkRecognition? _recognition;
        private double _inkRight, _inkBottom;

        internal Guid? InkPage => _pageId;
        internal ImmutableArray<NotesObject> InkItems => _ink;
        internal InkCanvasEditingMode InkMode { get; private set; } = InkCanvasEditingMode.None;
        public bool IsEditingCards => InkMode == InkCanvasEditingMode.None;
        public bool IsInkInputEnabled => !IsEditingCards;
        public bool IsDrawingInk => InkMode == InkCanvasEditingMode.Ink;
        public bool IsSelectingInk => InkMode == InkCanvasEditingMode.Select;
        public bool IsErasingInk => InkMode == InkCanvasEditingMode.EraseByStroke;
        public WorksCommand EditCards { get; }
        public WorksCommand DrawInk { get; }
        public WorksCommand LassoInk { get; }
        public WorksCommand EraseInk { get; }
        public WorksCommand RecognizeText { get; }
        public WorksCommand RecognizeMath { get; }
        public WorksCommand CopyRecognition { get; }
        public Visibility RecognizerVisibility => UiState.Visible(_owner.InkRecognizer is not null && IsSelectingInk);
        public Visibility RecognitionVisibility => UiState.Visible(Recognition is not null);
        public string RecognitionText => Recognition?.Value ?? "";

        internal NotesInkRecognition? Recognition
        {
            get => _recognition;
            set
            {
                if (!Set(ref _recognition, value)) return;
                Notify(nameof(RecognitionVisibility));
                Notify(nameof(RecognitionText));
                CopyRecognition.Requery();
            }
        }

        private bool CanUseInk() => _owner._inkCanvas is not null && _pageId.HasValue;

        private void SetInkMode(InkCanvasEditingMode mode)
        {
            if (mode == InkMode || !CommitPending()) return;
            InkMode = mode;
            if (!IsEditingCards) SetSelection(null);
            _owner.SyncInkMode();
            Notify(nameof(IsEditingCards)); Notify(nameof(IsInkInputEnabled));
            Notify(nameof(IsDrawingInk)); Notify(nameof(IsSelectingInk)); Notify(nameof(IsErasingInk));
            Notify(nameof(EmptyVisibility)); RefreshRecognition();
        }

        internal void RequeryInk()
        {
            EditCards.Requery(); DrawInk.Requery(); LassoInk.Requery(); EraseInk.Requery(); RefreshRecognition();
        }

        internal void RefreshRecognition()
        {
            if (Recognition is { } result && !IsCurrentRecognition(result)) Recognition = null;
            Notify(nameof(RecognizerVisibility));
            RecognizeText.Requery(); RecognizeMath.Requery();
        }

        internal bool ShowRecognition(NotesInkRecognition recognition)
        {
            if (!IsCurrentRecognition(recognition)) return false;
            if (string.IsNullOrWhiteSpace(recognition.Value)) { Status = "未识别到内容"; return true; }
            Recognition = recognition;
            Status = "已识别，可复制结果";
            return true;
        }

        private bool IsCurrentRecognition(NotesInkRecognition recognition) => IsSelectingInk &&
            Session?.Snapshot is { } snapshot && recognition.Request.WorkspaceId == snapshot.Id &&
            recognition.Request.PageId == InkPage && recognition.Request.Revision == snapshot.Revision &&
            recognition.Request.Samples.Select(sample => sample.Reference).ToHashSet().SetEquals(_owner.SelectedInk());
    }
}

/// <summary>Draws a transient document-selection outline using the brush supplied by the host template.</summary>
public sealed class NotesLassoPreview : FrameworkElement
{
    private IReadOnlyList<Point>? _points;

    public static readonly DependencyProperty OutlineProperty = DependencyProperty.Register(nameof(Outline), typeof(Brush),
        typeof(NotesLassoPreview), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? Outline { get => (Brush?)GetValue(OutlineProperty); set => SetValue(OutlineProperty, value); }

    internal void ShowPoints(IReadOnlyList<Point>? points)
    {
        _points = points;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if (Outline is not { } outline || _points is not { Count: >= 2 } points) return;
        var path = new StreamGeometry();
        using (var figure = path.Open())
        {
            figure.BeginFigure(points[0], isFilled: false, isClosed: false);
            for (int index = 1; index < points.Count; index++) figure.LineTo(points[index], isStroked: true, isSmoothJoin: true);
        }
        context.DrawGeometry(null, new Pen(outline, 1.6), path);
    }
}
