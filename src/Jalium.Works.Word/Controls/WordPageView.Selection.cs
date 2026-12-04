using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed partial class WordPageView
{
    private readonly LatestUiRequest _textPageRequest = new();
    private WordPageTextLayout? _textLayout;
    private TextRangePoint? _selectionAnchor;
    private WordPageCaret? _selectionFocus;
    private int _focusPage;
    private bool _trackingText;

    internal (TextRangePoint Start, TextRangePoint End, TextRangePoint Focus, int Paragraphs)? TextSelection(DocumentSnapshot snapshot)
    {
        if (!ReferenceEquals(snapshot, _snapshot) || _textLayout is not { } layout ||
            _selectionAnchor is not { } anchor || _selectionFocus is not { } focus) return null;
        var (start, end) = layout.InDocumentOrder(anchor, focus.Position);
        return (start, end, focus.Position, layout.ParagraphCount(start, end));
    }

    private async Task LoadTextPageAsync(DocumentSnapshot snapshot, int page)
    {
        using var request = _textPageRequest.Begin();
        if (request is null) return;
        try
        {
            var layout = await WordSdk.BuildPageTextLayoutAsync(snapshot, page + 1, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (!ReferenceEquals(_snapshot, snapshot) || _page != page) return;
                _textLayout = layout;
                UpdateTextSelection();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (ReferenceEquals(_snapshot, snapshot) && _page == page && _tools.PageImage is not null)
                    _tools.Message = $"当前页无法定位文字。{error.Message}";
            }).ConfigureAwait(false);
        }
    }

    private bool BeginTextSelection(MouseButtonEventArgs args)
    {
        if (HitText(args, snapToText: false) is not { } hit)
        {
            if ((args.KeyboardModifiers & ModifierKeys.Shift) == 0) ClearTextSelection();
            return false;
        }
        if (_selectionAnchor is null || (args.KeyboardModifiers & ModifierKeys.Shift) == 0)
            _selectionAnchor = hit.Position;
        SetSelectionFocus(hit);
        Focus();
        _trackingText = CaptureMouse();
        return true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_trackingText || HitText(e, snapToText: true) is not { } hit) return;
        SetSelectionFocus(hit);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_trackingText) return;
        if (HitText(e, snapToText: true) is { } hit) SetSelectionFocus(hit);
        FinishTextDrag();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        _trackingText = false;
    }

    private void FinishTextDrag()
    {
        if (!_trackingText) return;
        _trackingText = false;
        ReleaseMouseCapture();
    }

    private WordPageCaret? HitText(MouseEventArgs args, bool snapToText)
    {
        if (_textLayout is not { } layout || layout.PageNumber != _page + 1 ||
            _pageImage is not { ActualWidth: > 0, ActualHeight: > 0 } image || _tools.PageImage is null) return null;
        var point = args.GetPosition(image);
        return layout.HitTest(new(point.X * layout.Bounds.Width / image.ActualWidth,
            point.Y * layout.Bounds.Height / image.ActualHeight), snapToText);
    }

    private void SetSelectionFocus(WordPageCaret focus)
    {
        if (_focusPage == _page && _selectionFocus == focus) return;
        _selectionFocus = focus;
        _focusPage = _page;
        UpdateTextSelection();
    }

    private void ClearTextSelection()
    {
        FinishTextDrag();
        _selectionAnchor = null;
        _selectionFocus = null;
        UpdateTextSelection();
    }

    private void ResetTextPage()
    {
        _textPageRequest.Cancel();
        _textLayout = null;
        ClearTextSelection();
    }

    private bool CanCopySelection => _selectionAnchor is { } anchor && _selectionFocus is { } focus && anchor != focus.Position;

    private void CopySelection()
    {
        if (!CanCopySelection || _textLayout is not { } layout) return;
        try
        {
            Clipboard.SetText(layout.GetSelectionText(_selectionAnchor!, _selectionFocus!.Position));
        }
        catch (Exception error)
        {
            _tools.Message = $"无法复制页面选区。{error.Message}";
        }
    }

    private void UpdateTextSelection()
    {
        _tools.CopySelection.Requery();
        Geometry? caret = null, highlight = null;
        if (_tools.PageImage is not null && _textLayout is { } layout && layout.PageNumber == _page + 1 &&
            _selectionAnchor is { } anchor && _selectionFocus is { } focus)
        {
            double scaleX = _tools.PageWidth / layout.Bounds.Width, scaleY = _tools.PageHeight / layout.Bounds.Height;
            if (anchor == focus.Position && _focusPage == _page)
                caret = new RectangleGeometry(new Rect(focus.Bounds.X * scaleX, focus.Bounds.Y * scaleY, 1.5, focus.Bounds.Height * scaleY));
            else if (anchor != focus.Position)
            {
                var group = new GeometryGroup();
                foreach (var box in layout.GetSelectionBounds(anchor, focus.Position))
                    group.Children.Add(new RectangleGeometry(new Rect(box.X * scaleX, box.Y * scaleY, box.Width * scaleX, box.Height * scaleY)));
                if (group.Children.Count > 0) highlight = group;
            }
        }
        _tools.SelectionGeometry = highlight;
        _tools.CaretGeometry = caret;
    }
}
