using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Microsoft.Win32;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private readonly LatestUiRequest _annotationRead = new();
    private readonly LatestUiRequest _annotationSave = new();
    private PdfAnnotationPane? _annotationPane;
    private PdfAnnotationPoint? _annotationStart;
    private readonly List<PdfAnnotationPoint> _annotationStroke = [];
    private PdfAnnotationBox? _annotationCue;
    private int _annotationPage;
    private ReviewPlacement? _reviewPlacement;

    internal bool BeginReviewPlacement(int page, PdfAnnotationKind kind, Action<PdfAnnotationDraft> placed,
        Action invalid)
    {
        if (_pdf is null || _pageImage is null || page < 1 || page > _pdf.PageCount) return false;
        DismissAnnotations();
        SelectReviewPage(page);
        _reviewPlacement = new(page, kind, placed, invalid);
        return true;
    }

    internal void CancelReviewPlacement()
    {
        if (_reviewPlacement is null) return;
        _reviewPlacement = null;
        StopAnnotationGesture();
        SetAnnotationCue(null);
    }

    internal void ClearReviewCue()
    {
        CancelReviewPlacement();
        SetAnnotationCue(null);
    }

    internal void SelectReviewPage(int page)
    {
        if (page == CurrentPageNumber) return;
        CancelReviewPlacement();
        SetAnnotationCue(null);
        Navigate(page - 1);
    }

    internal void LocateReviewMark(int page, PdfAnnotationBox bounds)
    {
        CancelReviewPlacement();
        SelectReviewPage(page);
        SetAnnotationCue(bounds);
    }

    private PdfAnnotationKind? ActiveAnnotationPlacement =>
        _reviewPlacement is { } placement && placement.Page == CurrentPageNumber
            ? placement.Kind : _tools.AnnotationsVisible ? _annotationPane?.Placement : null;

    private sealed record ReviewPlacement(int Page, PdfAnnotationKind Kind, Action<PdfAnnotationDraft> Place, Action Invalid);

    private void AttachAnnotations()
    {
        _annotationPane = GetTemplateChild("PART_PdfAnnotations") as PdfAnnotationPane;
        if (_annotationPane is { } pane)
        {
            pane.Dismissed += CloseAnnotations;
            pane.CueChanged += ShowAnnotationCue;
            pane.SaveRequested += SaveAnnotationCopy;
        }
        else DismissAnnotations();
        if (_pageImage is { } image)
        {
            image.MouseLeftButtonDown += BeginAnnotationGesture;
            image.MouseMove += ContinueAnnotationGesture;
            image.MouseLeftButtonUp += FinishAnnotationGesture;
            image.LostMouseCapture += LoseAnnotationGesture;
        }
        _annotationPage = 0;
        OpenPendingAnnotation();
        RefreshAnnotations();
        _tools.AnnotationPartChanged();
    }

    private void DetachAnnotations()
    {
        CancelReviewPlacement();
        StopAnnotationGesture();
        if (_pageImage is { } image)
        {
            image.MouseLeftButtonDown -= BeginAnnotationGesture;
            image.MouseMove -= ContinueAnnotationGesture;
            image.MouseLeftButtonUp -= FinishAnnotationGesture;
            image.LostMouseCapture -= LoseAnnotationGesture;
        }
        if (_annotationPane is { } pane)
        {
            pane.Dismissed -= CloseAnnotations;
            pane.CueChanged -= ShowAnnotationCue;
            pane.SaveRequested -= SaveAnnotationCopy;
        }
        _annotationPane = null;
    }

    private void CloseAnnotations(object? sender, EventArgs e) => DismissAnnotations();
    private void ShowAnnotationCue(object? sender, PdfAnnotationBox? bounds) => SetAnnotationCue(bounds);

    private void DismissAnnotations()
    {
        _pendingAnnotationHit = null;
        CancelReviewPlacement();
        _tools.AnnotationsVisible = false;
        _annotationRead.Cancel();
        _annotationSave.Cancel();
        _annotationPage = 0;
        StopAnnotationGesture();
        SetAnnotationCue(null);
        _annotationPane?.Reset();
    }

    private void ToggleAnnotations()
    {
        if (_tools.AnnotationsVisible)
        {
            DismissAnnotations();
            return;
        }
        if (_model is null || _annotationPane is null || _pdf is null) return;
        DismissNavigation();
        DismissSignatures();
        DismissForms();
        DismissContentEdit();
        DismissOcr();
        DismissTextRecovery();
        DismissRedaction();
        _tools.OrganizationVisible = false;
        _tools.SearchVisible = false;
        _tools.AnnotationsVisible = true;
        RefreshAnnotations();
    }

    private void RefreshAnnotations()
    {
        int page = CurrentPageNumber;
        if (!_tools.AnnotationsVisible || _model is not { } model || _annotationPane is not { } pane ||
            _pdf is null || _annotationPage == page) return;
        _annotationPage = page;
        StopAnnotationGesture();
        pane.Reset();
        _ = ReadAnnotationsAsync(model, page);
    }

    private async Task ReadAnnotationsAsync(ModelPdf source, int page)
    {
        using var request = _annotationRead.Begin();
        if (request is null) return;
        _annotationPane?.ShowStatus("正在读取本页批注…");
        try
        {
            var data = await PdfAnnotationFile.ReadAsync(source, page, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (!ReferenceEquals(source, _model) || page != CurrentPageNumber || _annotationPane is not { } pane) return;
                var navigation = _pendingAnnotationHit;
                if (_readOnlySearchReview || navigation is not null)
                {
                    // Use the same visible threads as the service, including when returning to the page list.
                    data = new(page, false, [.. PdfReviewMessages.Project(navigation?.DocumentId ?? source.Id, data)
                        .Select(row => row.Annotation with { CanEdit = false, CanReply = false })]);
                }
                pane.ShowPage(data, _readOnlySearchReview || navigation is not null);
                if (navigation is null) return;
                if (PdfReviewMessages.Resolve(source.Id, navigation, data) is not { } hit)
                {
                    CancelAnnotationHit();
                    return;
                }
                _pendingAnnotationHit = null;
                pane.ShowMatch(hit, navigation.Location.Start);
                var box = hit.Annotation.Bounds;
                VisitDestination(this, new PdfPageDestination(page, Math.Max(0, box.Left - .12), Math.Max(0, box.Top - .15)));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                CancelAnnotationHit();
                _annotationPane?.ShowStatus("无法读取此页批注。");
                Report?.Invoke(error.Message);
            }).ConfigureAwait(false);
        }
    }

    private void SaveAnnotationCopy(object? sender, PdfAnnotationEdit edit)
    {
        if (sender is PdfAnnotationPane pane && ReferenceEquals(pane, _annotationPane) &&
            _model is { } source && Window.GetWindow(this) is { } window)
            _ = SaveAnnotationCopyAsync(window, pane, source, edit);
    }

    private async Task SaveAnnotationCopyAsync(Window window, PdfAnnotationPane pane, ModelPdf source, PdfAnnotationEdit edit)
    {
        using var request = _annotationSave.Begin();
        if (request is null) return;
        pane.SetBusy(true);
        try
        {
            var sourcePath = Session?.Path;
            pane.ShowStatus("正在准备批注副本…");
            var updated = await PdfAnnotationFile.EditAsync(source, edit, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (ChoosePdfCopyPath(window, sourcePath, "保存批注副本") is not { } path)
            {
                pane.ShowStatus("已取消保存，可继续编辑。");
                return;
            }
            await AtomicFile.WriteAsync(path, updated.Bytes.AsMemory(), overwrite: true, request.Token);
            pane.ShowStatus("已保存批注副本。");
            Report?.Invoke("已保存批注副本。");
            PageCopySaved?.Invoke(this, path);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException) { pane.ShowStatus(error.Message); }
        finally { pane.SetBusy(false); }
    }

    private static string? ChoosePdfCopyPath(Window window, string? sourcePath, string title)
    {
        var dialog = new SaveFileDialog
        {
            Title = title, Filter = "PDF 文档 (*.pdf)|*.pdf", DefaultExt = ".pdf",
            InitialDirectory = sourcePath is null ? "" : Path.GetDirectoryName(sourcePath) ?? ""
        };
        if (dialog.ShowDialog(window) != true) return null;
        string path = Path.GetFullPath(dialog.FileName);
        if (string.Equals(path, sourcePath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择与来源不同的文件名保存副本。");
        return path;
    }

    private void BeginAnnotationGesture(object sender, MouseButtonEventArgs e)
    {
        if (ActiveAnnotationPlacement is null || _bitmap is null ||
            _pageImage is not { } image || !image.CaptureMouse()) return;
        _annotationStart = Position(e);
        _annotationStroke.Clear();
        _annotationStroke.Add(_annotationStart.Value);
        e.Handled = true;
    }

    private void ContinueAnnotationGesture(object sender, MouseEventArgs e)
    {
        if (_annotationStart is not { } start || ActiveAnnotationPlacement is not { } kind) return;
        var point = Position(e);
        if (kind == PdfAnnotationKind.Ink && _annotationStroke.Count < 2048)
        {
            var previous = _annotationStroke[^1];
            if (Math.Abs(previous.X - point.X) + Math.Abs(previous.Y - point.Y) >= .001)
                _annotationStroke.Add(point);
        }
        if (kind is PdfAnnotationKind.Highlight or PdfAnnotationKind.Underline)
            SetAnnotationCue(Box(start, point));
        else if (kind == PdfAnnotationKind.Ink)
            SetAnnotationCue(StrokeBox(_annotationStroke));
        e.Handled = true;
    }

    private void FinishAnnotationGesture(object sender, MouseButtonEventArgs e)
    {
        if (_annotationStart is not { } start || ActiveAnnotationPlacement is not { } kind) return;
        var review = _reviewPlacement;
        var point = Position(e);
        var (bounds, stroke) = kind switch
        {
            PdfAnnotationKind.Note => (At(point, .035, .031), ImmutableArray<PdfAnnotationPoint>.Empty),
            PdfAnnotationKind.Stamp => (At(point, .12, .057), ImmutableArray<PdfAnnotationPoint>.Empty),
            PdfAnnotationKind.Ink => (StrokeBox(_annotationStroke), _annotationStroke.ToImmutableArray()),
            _ => (Box(start, point), ImmutableArray<PdfAnnotationPoint>.Empty)
        };
        StopAnnotationGesture();
        if (bounds.Right - bounds.Left < .003 || bounds.Bottom - bounds.Top < .003 ||
            (kind == PdfAnnotationKind.Ink && stroke.Length < 2))
        {
            SetAnnotationCue(null);
            if (review is not null) review.Invalid();
            else _annotationPane?.ShowStatus("请拖动鼠标绘制一个可见的批注区域。");
        }
        else
        {
            var draft = new PdfAnnotationDraft(kind, bounds, Stroke: stroke);
            if (review is not null)
            {
                _reviewPlacement = null;
                SetAnnotationCue(bounds);
                review.Place(draft);
            }
            else _annotationPane?.Place(draft);
        }
        e.Handled = true;
    }

    private void LoseAnnotationGesture(object sender, MouseEventArgs e)
    {
        if (_annotationStart is null) return;
        _annotationStart = null;
        _annotationStroke.Clear();
        SetAnnotationCue(null);
    }

    private void StopAnnotationGesture()
    {
        bool captured = _annotationStart.HasValue;
        _annotationStart = null;
        _annotationStroke.Clear();
        if (captured) _pageImage?.ReleaseMouseCapture();
    }

    private void SetAnnotationCue(PdfAnnotationBox? bounds)
    {
        _annotationCue = bounds;
        _tools.AnnotationCueChanged();
    }

    private PdfAnnotationPoint Position(MouseEventArgs e)
    {
        var image = _pageImage!;
        Point p = e.GetPosition(image);
        return new(Math.Clamp(p.X / Math.Max(1, image.ActualWidth), 0, 1),
            Math.Clamp(p.Y / Math.Max(1, image.ActualHeight), 0, 1));
    }

    private static PdfAnnotationBox Box(PdfAnnotationPoint a, PdfAnnotationPoint b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    private static PdfAnnotationBox At(PdfAnnotationPoint point, double width, double height)
    {
        double x = Math.Min(point.X, 1 - width), y = Math.Min(point.Y, 1 - height);
        return new(x, y, x + width, y + height);
    }

    private static PdfAnnotationBox StrokeBox(List<PdfAnnotationPoint> stroke) =>
        new(Math.Max(0, stroke.Min(p => p.X) - .008), Math.Max(0, stroke.Min(p => p.Y) - .008),
            Math.Min(1, stroke.Max(p => p.X) + .008), Math.Min(1, stroke.Max(p => p.Y) + .008));

    private sealed partial class ReaderTools
    {
        private bool _annotationsVisible;
        public WorksCommand AnnotationCommand { get; }
        public Visibility AnnotationButtonVisibility => UiState.Visible(_owner._annotationPane is not null);
        public Visibility AnnotationVisibility => UiState.Visible(_annotationsVisible);
        public Visibility AnnotationCueVisibility => UiState.Visible(_owner._annotationCue.HasValue);
        public Thickness AnnotationCueMargin => _owner._annotationCue is { } box
            ? new(box.Left * PageWidth, box.Top * PageHeight, 0, 0) : new(0);
        public double AnnotationCueWidth => _owner._annotationCue is { } box ? (box.Right - box.Left) * PageWidth : 0;
        public double AnnotationCueHeight => _owner._annotationCue is { } box ? (box.Bottom - box.Top) * PageHeight : 0;

        internal bool AnnotationsVisible
        {
            get => _annotationsVisible;
            set
            {
                if (!Set(ref _annotationsVisible, value)) return;
                Notify(nameof(AnnotationVisibility));
                PageLinksChanged();
            }
        }

        internal void AnnotationPartChanged()
        {
            Notify(nameof(AnnotationButtonVisibility));
            AnnotationCommand.Requery();
        }

        internal void AnnotationCueChanged()
        {
            Notify(nameof(AnnotationCueVisibility));
            Notify(nameof(AnnotationCueMargin));
            Notify(nameof(AnnotationCueWidth));
            Notify(nameof(AnnotationCueHeight));
        }
    }
}
