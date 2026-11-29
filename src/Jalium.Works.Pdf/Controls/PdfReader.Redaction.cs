using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private readonly LatestUiRequest _redaction = new();
    private PdfRedactionPane? _redactionPane;
    private ImmutableArray<PdfRedactionRegion> _redactionRegions = [];
    private PdfAnnotationPoint? _redactionStart;
    private PdfAnnotationBox? _redactionDraft;

    private bool MayRedact => _pdf is not null && !IsProtected && _redactionPane is not null;

    private void AttachRedaction()
    {
        _redactionPane = GetTemplateChild("PART_PdfRedaction") as PdfRedactionPane;
        if (_redactionPane is { } pane)
        {
            pane.RestoreRegions(_redactionRegions);
            pane.Dismissed += CloseRedaction;
            pane.RegionsChanged += RedactionRegionsChanged;
            pane.PageRequested += VisitRedactionPage;
            pane.BrowseRequested += BrowseRedactionCopy;
            pane.CopyRequested += SaveRedactionCopy;
            if (_tools.RedactionVisible) StartRedactionPane(pane);
        }
        else _tools.RedactionVisible = false;
        if (_pageImage is { } image)
        {
            image.MouseLeftButtonDown += BeginRedactionGesture;
            image.MouseMove += ContinueRedactionGesture;
            image.MouseLeftButtonUp += FinishRedactionGesture;
            image.LostMouseCapture += LoseRedactionGesture;
        }
        _tools.RedactionPartChanged();
    }

    private void DetachRedaction()
    {
        _redaction.Cancel();
        StopRedactionGesture();
        if (_pageImage is { } image)
        {
            image.MouseLeftButtonDown -= BeginRedactionGesture;
            image.MouseMove -= ContinueRedactionGesture;
            image.MouseLeftButtonUp -= FinishRedactionGesture;
            image.LostMouseCapture -= LoseRedactionGesture;
        }
        if (_redactionPane is { } pane)
        {
            pane.Dismissed -= CloseRedaction;
            pane.RegionsChanged -= RedactionRegionsChanged;
            pane.PageRequested -= VisitRedactionPage;
            pane.BrowseRequested -= BrowseRedactionCopy;
            pane.CopyRequested -= SaveRedactionCopy;
        }
        _redactionPane = null;
    }

    private void ResetRedaction()
    {
        DismissRedaction();
        _redactionRegions = [];
        _redactionPane?.Reset();
    }

    private void CloseRedaction(object? sender, EventArgs e) => DismissRedaction();
    private void DismissRedaction()
    {
        if (!_tools.RedactionVisible) return;
        _redaction.Cancel();
        _tools.RedactionVisible = false;
        StopRedactionGesture();
        _redactionPane?.CancelCopy();
        _tools.RedactionBoxesChanged();
    }

    private void ToggleRedaction()
    {
        if (_tools.RedactionVisible)
        {
            DismissRedaction();
            return;
        }
        if (!MayRedact || _redactionPane is not { } pane) return;
        DismissNavigation();
        DismissSignatures();
        DismissAnnotations();
        DismissForms();
        DismissContentEdit();
        DismissOcr();
        DismissTextRecovery();
        _tools.OrganizationVisible = false;
        _tools.SearchVisible = false;
        _tools.RedactionVisible = true;
        StartRedactionPane(pane);
        _tools.RedactionBoxesChanged();
    }

    private void StartRedactionPane(PdfRedactionPane pane)
    {
        pane.SetPage(CurrentPageNumber);
        pane.Start(SuggestPdfCopy(Session?.Path, "已脱敏", "已脱敏副本"));
    }

    private void RefreshRedaction()
    {
        if (!_tools.RedactionVisible) return;
        StopRedactionGesture();
        _redactionPane?.SetPage(CurrentPageNumber);
        _tools.RedactionBoxesChanged();
    }

    private void RedactionRegionsChanged(object? sender, EventArgs e)
    {
        if (_redactionPane is not { } pane) return;
        _redactionRegions = pane.Regions;
        _tools.RedactionBoxesChanged();
    }

    private void VisitRedactionPage(object? sender, int page)
    {
        if (_tools.RedactionVisible && _page + 1 != page) Navigate(page - 1);
    }

    private void BeginRedactionGesture(object sender, MouseButtonEventArgs e)
    {
        if (!_tools.RedactionVisible || _redactionPane?.CanMark != true || _bitmap is null ||
            _pageImage is not { } image || !image.CaptureMouse()) return;
        _redactionStart = Position(e);
        e.Handled = true;
    }

    private void ContinueRedactionGesture(object sender, MouseEventArgs e)
    {
        if (_redactionStart is not { } start) return;
        _redactionDraft = Box(start, Position(e));
        _tools.RedactionBoxesChanged();
        e.Handled = true;
    }

    private void FinishRedactionGesture(object sender, MouseButtonEventArgs e)
    {
        if (_redactionStart is not { } start || _redactionPane is not { } pane) return;
        var bounds = Box(start, Position(e));
        StopRedactionGesture();
        if ((_tools.PageWidth * (bounds.Right - bounds.Left)) >= 3 && (_tools.PageHeight * (bounds.Bottom - bounds.Top)) >= 3)
            pane.Add(bounds);
        _tools.RedactionBoxesChanged();
        e.Handled = true;
    }

    private void LoseRedactionGesture(object sender, MouseEventArgs e)
    {
        if (_redactionStart is null) return;
        _redactionStart = null;
        _redactionDraft = null;
        _tools.RedactionBoxesChanged();
    }

    private void StopRedactionGesture()
    {
        bool captured = _redactionStart.HasValue;
        _redactionStart = null;
        _redactionDraft = null;
        if (captured) _pageImage?.ReleaseMouseCapture();
    }

    private void BrowseRedactionCopy(object? sender, EventArgs e)
    {
        if (sender is not PdfRedactionPane pane || !ReferenceEquals(pane, _redactionPane) ||
            !MayRedact || Window.GetWindow(this) is not { } window) return;
        try
        {
            if (ChoosePdfCopyPath(window, Session?.Path, "选择脱敏副本的位置") is { } path)
                pane.SetPath(path);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { pane.SetStatus(error.Message); }
    }

    private void SaveRedactionCopy(object? sender, PdfRedactionPane.CopyRequest copy)
    {
        if (sender is PdfRedactionPane pane && ReferenceEquals(pane, _redactionPane) &&
            _tools.RedactionVisible && MayRedact && _model is { } source)
            _ = SaveRedactionCopyAsync(pane, source, copy);
    }

    private async Task SaveRedactionCopyAsync(PdfRedactionPane pane, ModelPdf source, PdfRedactionPane.CopyRequest copy)
    {
        using var request = _redaction.Begin();
        if (request is null) return;
        pane.SetBusy(true);
        try
        {
            string path = RequireNewPdfCopyPath(copy.Path, Session?.Path);
            pane.SetStatus("正在生成脱敏副本…");
            var progress = new RedactionProgress(value =>
                _ = UiState.PublishAsync(Dispatcher, request,
                    () => pane.SetStatus($"正在处理第 {value.RenderedPages} / {value.TotalPages} 页…")));
            var sanitized = await PdfSdk.CreatePlatformRedactedCopyAsync(source, copy.Regions, PdfRedaction.DefaultDpi, progress,
                request.Token).ConfigureAwait(false);
            await AtomicFile.WriteAsync(path, sanitized.Bytes.AsMemory(), overwrite: false, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                pane.CancelCopy();
                pane.SetStatus("已保存脱敏副本。");
                Report?.Invoke("已保存脱敏副本。");
                PageCopySaved?.Invoke(this, path);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () => pane.SetStatus(error.Message)).ConfigureAwait(false);
        }
        finally
        {
            await UiState.PublishAsync(Dispatcher, request, () => pane.SetBusy(false)).ConfigureAwait(false);
        }
    }

    private sealed class RedactionProgress(Action<PdfRedactionProgress> publish) : IProgress<PdfRedactionProgress>
    {
        public void Report(PdfRedactionProgress value) => publish(value);
    }

    private sealed record RedactionOverlay(Thickness Position, double Width, double Height, double Opacity);

    private sealed partial class ReaderTools
    {
        private bool _redactionVisible;
        public WorksCommand RedactionCommand { get; }
        public Visibility RedactionButtonVisibility => UiState.Visible(_owner._redactionPane is not null);
        public Visibility RedactionVisibility => UiState.Visible(_redactionVisible);
        internal bool RedactionVisible
        {
            get => _redactionVisible;
            set
            {
                if (!Set(ref _redactionVisible, value)) return;
                Notify(nameof(RedactionVisibility));
                PageLinksChanged();
            }
        }

        public ImmutableArray<RedactionOverlay> RedactionBoxes
        {
            [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RedactionOverlay))]
            get
            {
                if (!_redactionVisible) return [];
                var selected = _owner._redactionPane?.Selection;
                var overlays = ImmutableArray.CreateBuilder<RedactionOverlay>();
                foreach (var region in _owner._redactionRegions)
                    if (region.PageNumber == _owner.CurrentPageNumber)
                        overlays.Add(Overlay(region.Bounds, region == selected ? .9 : .65));
                if (_owner._redactionDraft is { } draft) overlays.Add(Overlay(draft, .46));
                return overlays.ToImmutable();
            }
        }

        private RedactionOverlay Overlay(PdfAnnotationBox box, double opacity) =>
            new(new(box.Left * PageWidth, box.Top * PageHeight, 0, 0),
                (box.Right - box.Left) * PageWidth, (box.Bottom - box.Top) * PageHeight, opacity);

        internal void RedactionPartChanged()
        {
            Notify(nameof(RedactionButtonVisibility));
            RedactionCommand.Requery();
        }

        internal void RedactionBoxesChanged() => Notify(nameof(RedactionBoxes));
    }
}
