using Jalium.UI;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed partial class WordPageView
{
    private WordPageTextLayout? _textLayout;
    private TextRangePoint? _selectionAnchor;
    private WordPageCaret? _selectionFocus;
    private WordPageTextSelection? _multipleSelection, _dragBase;
    private LayoutPoint? _rectangleOrigin;
    private Point? _textPressPosition;
    private LayoutRect? _dragRectangle;
    private int _focusPage;
    private bool _trackingText, _rectangleMode;

    internal (TextRangePoint Start, TextRangePoint End, TextRangePoint Focus, int Paragraphs)? TextSelection(DocumentSnapshot snapshot)
    {
        if (!ReferenceEquals(snapshot, _snapshot)) return null;
        if (_editing && _editPoint is { } point && (_selectionFocus is null || _textLayout is null))
            return (point, point, point, 1);
        if (_textLayout is not { } layout || _selectionAnchor is not { } anchor || _selectionFocus is not { } focus) return null;
        if (_multipleSelection is { IsEmpty: false })
            return (focus.Position, focus.Position, focus.Position, 1);
        var (start, end) = layout.InDocumentOrder(anchor, focus.Position);
        return (start, end, focus.Position, layout.ParagraphCount(start, end));
    }

    internal WordPageTextSelection? CurrentTextSelection(DocumentSnapshot snapshot) =>
        ReferenceEquals(snapshot, _snapshot) && _textLayout is { } layout ? ActiveSelection(layout) : null;

    private bool BeginTextSelection(MouseButtonEventArgs args)
    {
        if (PageTextPoint(args) is not { } page) return false;
        _editComposition?.Cancel();
        var modifiers = args.KeyboardModifiers;
        bool append = (modifiers & ModifierKeys.Control) != 0;
        bool extend = (modifiers & ModifierKeys.Shift) != 0;
        bool rectangular = _rectangleMode || (modifiers & ModifierKeys.Alt) != 0;
        if (page.Layout.HitTest(page.Point, snapToText: _editing || rectangular) is not { } hit)
        {
            if (!append && !extend) ClearTextSelection();
            return false;
        }

        _textPressPosition = args.GetPosition(this);
        _typingFormat = null;
        _dragBase = append ? ActiveSelection(page.Layout) : null;
        _multipleSelection = _dragBase;
        _rectangleOrigin = rectangular ? page.Point : null;
        if (_selectionAnchor is null || append || rectangular || !extend)
            _selectionAnchor = hit.Position;
        EndTyping();
        if (_editing) _tools.Message = "";
        SetSelectionFocus(hit, forceRefresh: true);
        FocusPageInput();
        _trackingText = CaptureMouse();
        if (!_trackingText) FinishTextDrag();
        return true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_trackingText) return;
        UpdateTextDrag(e);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_trackingText) return;
        UpdateTextDrag(e);
        FinishTextDrag();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        FinishTextDrag(release: false);
    }

    private void UpdateTextDrag(MouseEventArgs args)
    {
        if (_textPressPosition is { } press)
        {
            var position = args.GetPosition(this);
            if (Math.Abs(position.X - press.X) < 1 && Math.Abs(position.Y - press.Y) < 1) return;
            _textPressPosition = null;
        }
        if (PageTextPoint(args) is not { } page || page.Layout.HitTest(page.Point, snapToText: true) is not { } hit) return;
        if (_rectangleOrigin is { } origin)
        {
            var rectangle = new LayoutRect(Math.Min(origin.X, page.Point.X), Math.Min(origin.Y, page.Point.Y),
                Math.Abs(origin.X - page.Point.X), Math.Abs(origin.Y - page.Point.Y));
            _dragRectangle = rectangle;
            var selected = page.Layout.SelectRectangle(rectangle);
            _multipleSelection = _dragBase is { } previous ? page.Layout.SelectText(previous.Ranges.Concat(selected.Ranges)) : selected;
            _selectionAnchor = hit.Position;
        }
        else if (_dragBase is { } prior && _selectionAnchor is { } anchor)
            _multipleSelection = page.Layout.SelectText(prior.Ranges.Add(new(anchor, hit.Position)));

        SetSelectionFocus(hit, forceRefresh: _rectangleOrigin.HasValue || _dragBase is not null);
    }

    private void FinishTextDrag(bool release = true)
    {
        bool wasTracking = _trackingText;
        _trackingText = false;
        _textPressPosition = null;
        _dragBase = null;
        _rectangleOrigin = null;
        _dragRectangle = null;
        _tools.RectangleGeometry = null;
        if (release && wasTracking) ReleaseMouseCapture();
        if (wasTracking) RefreshCharacterFormatting();
    }

    private (WordPageTextLayout Layout, LayoutPoint Point)? PageTextPoint(MouseEventArgs args)
    {
        if (_textLayout is not { } layout || layout.PageNumber != _page + 1 ||
            _pageImage is not { ActualWidth: > 0, ActualHeight: > 0 } image || _tools.PageImage is null) return null;
        var point = args.GetPosition(image);
        return (layout, new(
            Math.Clamp(point.X * layout.Bounds.Width / image.ActualWidth, 0, layout.Bounds.Width),
            Math.Clamp(point.Y * layout.Bounds.Height / image.ActualHeight, 0, layout.Bounds.Height)));
    }

    private void SetSelectionFocus(WordPageCaret focus, bool forceRefresh = false)
    {
        if (!forceRefresh && _focusPage == _page && _selectionFocus == focus) return;
        _selectionFocus = focus;
        if (_editing) _editPoint = focus.Position;
        _focusPage = _page;
        UpdateTextSelection();
    }

    private void ClearTextSelection()
    {
        FinishTextDrag();
        _multipleSelection = null;
        _selectionAnchor = null;
        _selectionFocus = null;
        _editPoint = null;
        EndTyping();
        UpdateTextSelection();
    }

    private void ResetTextPage()
    {
        _textLayout = null;
        _rectangleMode = false;
        _tools.RefreshSelectionMode();
        ClearTextSelection();
    }

    private void ToggleRectangleSelection()
    {
        _editComposition?.Cancel();
        FinishTextDrag();
        _rectangleMode = !_rectangleMode;
        _tools.RefreshSelectionMode();
        FocusPageInput();
    }

    private bool CancelSelectionMode()
    {
        if (!_rectangleMode && _multipleSelection is not { IsEmpty: false } && !_rectangleOrigin.HasValue) return false;
        FinishTextDrag();
        _rectangleMode = false;
        _multipleSelection = null;
        _selectionAnchor = _selectionFocus?.Position ?? _editPoint;
        _tools.RefreshSelectionMode();
        UpdateTextSelection();
        FocusPageInput();
        return true;
    }

    private bool CanCopySelection => _textLayout is not null && (_multipleSelection is { IsEmpty: false } ||
        _selectionAnchor is { } anchor && _selectionFocus is { } focus && anchor != focus.Position);

    private WordPageTextSelection? ActiveSelection(WordPageTextLayout layout) =>
        _multipleSelection is { IsEmpty: false } selection ? selection :
        _selectionAnchor is { } anchor && _selectionFocus is { } focus && anchor != focus.Position
            ? layout.SelectText([new(anchor, focus.Position)]) : null;

    private void CopySelection() => CopySelectionToClipboard();

    private bool CopySelectionToClipboard()
    {
        if (!CanCopySelection || _textLayout is not { } layout) return false;
        try
        {
            if (ActiveSelection(layout) is not { IsEmpty: false } selection) return false;
            Clipboard.SetText(layout.GetSelectionText(selection));
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _tools.Message = $"无法复制页面选区。{error.Message}";
            return false;
        }
    }

    private void UpdateTextSelection()
    {
        _tools.RefreshSelectionCommands();
        Geometry? caret = null, highlight = null, rectangle = null;
        if (_tools.PageImage is not null && _textLayout is { } layout && layout.PageNumber == _page + 1)
        {
            double scaleX = _tools.PageWidth / layout.Bounds.Width, scaleY = _tools.PageHeight / layout.Bounds.Height;
            var boxes = _multipleSelection is { IsEmpty: false } selection ? layout.GetSelectionBounds(selection) :
                _selectionAnchor is { } anchor && _selectionFocus is { } focus && anchor != focus.Position
                    ? layout.GetSelectionBounds(anchor, focus.Position) : [];
            if (!boxes.IsEmpty)
            {
                var group = new GeometryGroup();
                foreach (var box in boxes)
                    group.Children.Add(new RectangleGeometry(ToDisplay(box)));
                highlight = group;
            }
            if (!HasInputComposition && !CanCopySelection && _focusPage == _page && _selectionFocus is { } point)
            {
                var position = ToDisplay(point.Bounds);
                caret = new RectangleGeometry(new Rect(position.X, position.Y, 1.5, position.Height));
            }
            if (_dragRectangle is { Width: > 0, Height: > 0 } drag)
                rectangle = new RectangleGeometry(ToDisplay(drag));

            Rect ToDisplay(LayoutRect value) => new(value.X * scaleX, value.Y * scaleY, value.Width * scaleX, value.Height * scaleY);
        }
        _tools.SelectionGeometry = highlight;
        _tools.CaretGeometry = caret;
        _tools.RectangleGeometry = rectangle;
        UpdateSearchGeometry();
        UpdateEditInput();
        RefreshCharacterFormatting();
        EditingHost?.StatisticsSelectionChanged();
    }
}
