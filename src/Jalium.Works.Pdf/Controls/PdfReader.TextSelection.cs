using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Input;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private readonly LatestUiRequest _readTextPage = new();
    private PdfTextPage? _textPage;
    private PdfTextSelection? _textSelection;
    private TextDrag? _textDrag;
    private int _requestedTextPage;
    private bool _textUnderPointer;

    private bool CanSelectPageText => MayExtract && _bitmap is not null && !IsPrintPreview
        && _tools.OrganizerVisibility != Visibility.Visible && !_tools.AnnotationsVisible && !_tools.RedactionVisible
        && ActiveAnnotationPlacement is null;

    private void AttachTextSelection()
    {
        if (_pageImage is not { } image) return;
        image.MouseLeftButtonDown += StartTextDrag;
        image.MouseMove += MoveTextDrag;
        image.MouseLeftButtonUp += FinishTextDrag;
        image.MouseLeave += LeavePageText;
        image.LostMouseCapture += LoseTextCapture;
        image.KeyDown += PageTextShortcut;
        LoadTextPage();
    }

    private void DetachTextSelection()
    {
        StopTextDrag();
        SetTextUnderPointer(false);
        if (_pageImage is not { } image) return;
        image.MouseLeftButtonDown -= StartTextDrag;
        image.MouseMove -= MoveTextDrag;
        image.MouseLeftButtonUp -= FinishTextDrag;
        image.MouseLeave -= LeavePageText;
        image.LostMouseCapture -= LoseTextCapture;
        image.KeyDown -= PageTextShortcut;
    }

    private void ResetTextSelection()
    {
        _readTextPage.Cancel();
        _requestedTextPage = 0;
        _textPage = null;
        StopTextDrag();
        SetTextSelection(null);
        SetTextUnderPointer(false);
    }

    private void LoadTextPage()
    {
        if (_pageImage is null || _bitmap is null || IsPrintPreview || _access is not { Info.MayExtract: true } access ||
            _requestedTextPage == CurrentPageNumber)
            return;

        _requestedTextPage = CurrentPageNumber;
        _ = ReadTextPageAsync(access, _requestedTextPage);
    }

    private async Task ReadTextPageAsync(PdfReadAccess access, int page)
    {
        using var request = _readTextPage.Begin();
        if (request is null) return;
        try
        {
            var text = await access.ReadTextPageAsync(page, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (ReferenceEquals(access, _access) && page == CurrentPageNumber)
                {
                    _textPage = text;
                    if (_pendingTextHit is not null) RevealTextHit(text);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The page can still be read and printed when its text geometry is unavailable.
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (ReferenceEquals(access, _access) && page == CurrentPageNumber) CancelTextHit();
            }).ConfigureAwait(false);
        }
    }

    private void StartTextDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || !CanSelectPageText || _pageImage is not { } image) return;

        SetTextSelection(null);
        if (_textPage is not { } text) return;
        if (!text.HasText)
        {
            Report?.Invoke("此页没有可选文字，可能是扫描页，或文字位置无法解析。");
            return;
        }

        var position = e.GetPosition(image);
        if (HitPageText(text, position) is not int anchor || !image.CaptureMouse()) return;
        _textDrag = new TextDrag(anchor, position);
        image.Focus();
        SetTextUnderPointer(true);
        e.Handled = true;
    }

    private void MoveTextDrag(object sender, MouseEventArgs e)
    {
        if (!CanSelectPageText || _pageImage is not { } image || _textPage is not { } text)
        {
            if (_textDrag is not null)
            {
                StopTextDrag();
                SetTextSelection(null);
            }
            SetTextUnderPointer(false);
            return;
        }

        var position = e.GetPosition(image);
        if (_textDrag is { } drag)
        {
            ExtendTextDrag(text, drag, position);
            e.Handled = true;
        }
        else
            SetTextUnderPointer(HitPageText(text, position) is not null);
    }

    private void FinishTextDrag(object sender, MouseButtonEventArgs e)
    {
        if (_textDrag is not { } drag) return;
        if (CanSelectPageText && _pageImage is { } image && _textPage is { } text)
        {
            var position = e.GetPosition(image);
            ExtendTextDrag(text, drag, position);
            SetTextUnderPointer(HitPageText(text, position) is not null);
        }
        else
            SetTextSelection(null);
        StopTextDrag();
        e.Handled = true;
    }

    private void ExtendTextDrag(PdfTextPage text, TextDrag drag, Point position)
    {
        double dx = position.X - drag.Position.X;
        double dy = position.Y - drag.Position.Y;
        if ((_textSelection is null && dx * dx + dy * dy < 9) ||
            HitPageText(text, position, nearest: true) is not int active)
            return;

        if (_textSelection is not { } selected || selected.Start != Math.Min(drag.Anchor, active) ||
            selected.End != Math.Max(drag.Anchor, active))
            SetTextSelection(text.Select(drag.Anchor, active));
    }

    private int? HitPageText(PdfTextPage text, Point point, bool nearest = false)
    {
        if (_pageImage is not { ActualWidth: > 0, ActualHeight: > 0 } image) return null;
        double x = point.X / image.ActualWidth;
        double y = point.Y / image.ActualHeight;
        if (nearest) return text.HitTest(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1), nearest: true);
        return x is >= 0 and <= 1 && y is >= 0 and <= 1 ? text.HitTest(x, y) : null;
    }

    private void LeavePageText(object sender, MouseEventArgs e)
    {
        if (_textDrag is null) SetTextUnderPointer(false);
    }

    private void LoseTextCapture(object sender, MouseEventArgs e)
    {
        if (_textDrag is null) return;
        _textDrag = null;
        SetTextSelection(null);
        SetTextUnderPointer(false);
    }

    private void StopTextDrag()
    {
        if (_textDrag is null) return;
        _textDrag = null;
        _pageImage?.ReleaseMouseCapture();
    }

    private void PageTextShortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (_textDrag is not null || _textSelection is not null))
        {
            StopTextDrag();
            SetTextSelection(null);
            e.Handled = true;
        }
        else if (e.Key == Key.C && (e.KeyboardModifiers &
            (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt)) == ModifierKeys.Control &&
            CanSelectPageText && _textSelection is { PageNumber: var page, Text: { Length: > 0 } text } &&
            page == CurrentPageNumber)
        {
            _copy.Cancel();
            try
            {
                Clipboard.SetText(text);
                Report?.Invoke("已复制所选 PDF 文字。");
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Report?.Invoke(error.Message);
            }
            e.Handled = true;
        }
    }

    private void SetTextSelection(PdfTextSelection? value)
    {
        if (_textSelection == value) return;
        _textSelection = value;
        _tools.NotifyTextSelectionGeometry();
    }

    private void SetTextUnderPointer(bool value)
    {
        if (_textUnderPointer == value) return;
        _textUnderPointer = value;
        _tools.NotifyTextSelectionCursor();
    }

    private readonly record struct TextDrag(int Anchor, Point Position);

    private sealed partial class ReaderTools
    {
        public bool TextUnderPointer => _owner._textUnderPointer;
        public ImmutableArray<PageTextCue> TextSelectionCues =>
            _owner._bitmap is not null && _owner._textSelection is { } selection && selection.PageNumber == _owner.CurrentPageNumber
                ? PageTextCues(selection.Bounds) : [];

        internal void NotifyTextSelectionGeometry() => Notify(nameof(TextSelectionCues));
        internal void NotifyTextSelectionCursor() => Notify(nameof(TextUnderPointer));
    }
}
