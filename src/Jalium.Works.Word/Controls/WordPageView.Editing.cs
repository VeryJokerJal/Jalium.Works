using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Word;

public sealed partial class WordPageView
{
    private TextBox? _editInput;
    private EditorComposition? _editComposition;
    private string? _awaitingImeText;
    private TextRangePoint? _editPoint, _committingCaret;
    private bool _editing, _resettingInput, _clearInputPosted, _selectPageEdge, _trailingEdge;
    private string _acceptedInput = "";
    private Guid _typingGroup;
    private DateTime _lastInput;
    private double? _preferredX;
    private bool? _lineEntryForward;

    internal WordEditor? EditingHost { get; set; }
    internal TextRangePoint? ChartPastePosition => _editing ? _editPoint : null;
    internal bool HasInputComposition => _editing && _editComposition?.IsComposing == true;

    private bool CanBeginEditing => !_disposed && _editInput is not null && _printJob is null &&
        _snapshot is { } snapshot && EditingHost?.CanEditFixedPage(snapshot) == true;

    private void BindEditInput()
    {
        _editInput = GetTemplateChild("PART_PageTextInput") as TextBox;
        if (_editInput is not null)
        {
            _editInput.IsUndoEnabled = false;
            _editComposition = new(_editInput);
            _editComposition.Accepted += PageCompositionAccepted;
            _editComposition.ActivityChanged += PageCompositionActivityChanged;
            _editInput.TextChanged += OnPageInputChanged;
        }
        _tools.RefreshEditing();
    }

    private void UnbindEditInput()
    {
        if (_editInput is not null) _editInput.TextChanged -= OnPageInputChanged;
        if (_editComposition is { } composition)
        {
            composition.Accepted -= PageCompositionAccepted;
            composition.ActivityChanged -= PageCompositionActivityChanged;
            composition.Dispose();
            _editComposition = null;
        }
        _editInput = null;
        _awaitingImeText = null;
        _acceptedInput = "";
    }

    private void TogglePageEditing()
    {
        if (_editing)
        {
            StopPageEditing();
            Focus();
            return;
        }
        if (!CanBeginEditing) return;
        _editing = true;
        var caret = _focusPage == _page ? _selectionFocus : null;
        caret ??= _textLayout?.PageEdge(trailing: false);
        if (caret is { } active)
        {
            _selectionAnchor ??= active.Position;
            _editPoint = active.Position;
            SetSelectionFocus(active);
        }
        UpdateTextSelection();
        _tools.RefreshEditing();
        FocusPageInput();
    }

    private void StopPageEditing()
    {
        _tools.Guide.Close(focus: false);
        _editing = false;
        _editPoint = _committingCaret = null;
        _selectPageEdge = false;
        _lineEntryForward = null;
        _typingFormat = null;
        _editComposition?.Cancel();
        ResetInput();
        EndTyping();
        _tools.Message = "";
        _tools.RefreshEditing();
        UpdateTextSelection();
    }

    internal void ActivatePage() => FocusPageInput();

    private void FocusPageInput()
    {
        if (!_editing || _editPoint is null || _editInput is not { } input)
        {
            Focus();
            return;
        }
        if (input.Focus()) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_editing && _editPoint is not null && ReferenceEquals(_editInput, input) && IsKeyboardFocusWithin) input.Focus();
        });
    }

    private void OnPageInputChanged(object? sender, TextChangedEventArgs args)
    {
        if (_resettingInput || !_editing || _editInput is not { } input || _editComposition?.IsProvisional == true)
            return;

        string value = input.Text;
        string added = value.StartsWith(_acceptedInput, StringComparison.Ordinal) ? value[_acceptedInput.Length..] : "";
        _acceptedInput = value;
        if (added.Length != 0)
        {
            bool composition = string.Equals(_awaitingImeText, added, StringComparison.Ordinal);
            _awaitingImeText = null;
            ApplyText(added, typing: !composition);
        }
        QueueInputReset();
    }

    private void PageCompositionAccepted(object? sender, CompositionResultEventArgs args)
    {
        if (!_editing || _editInput is not { } input || args.Result is not { Length: > 0 } result)
            return;

        // Windows forwards the result to the input field before CompositionEnded.
        // Linux and macOS raise CompositionEnded first and route the text afterwards.
        if (input.Text != _acceptedInput && input.Text.EndsWith(result, StringComparison.Ordinal))
        {
            _acceptedInput = input.Text;
            ApplyText(result);
        }
        else
        {
            _awaitingImeText = result;
        }
        QueueInputReset();
    }

    private void PageCompositionActivityChanged(object? sender, EventArgs args)
    {
        if (!_editing) return;
        EndTyping();
        UpdateTextSelection();
        if (HasInputComposition) ScrollToEditCaret();
        else QueueInputReset();
    }

    private void QueueInputReset()
    {
        if (_clearInputPosted) return;
        _clearInputPosted = true;
        Dispatcher.BeginInvoke(() =>
        {
            _clearInputPosted = false;
            if (!_disposed) ResetInput();
        });
    }

    private void ResetInput()
    {
        if (_editComposition?.IsProvisional == true) return;
        _awaitingImeText = null;
        _acceptedInput = "";
        if (_editInput is not { Text.Length: > 0 } input) return;
        _resettingInput = true;
        try { input.Text = ""; }
        finally { _resettingInput = false; }
    }

    private void EndTyping()
    {
        _typingGroup = Guid.Empty;
        _preferredX = null;
    }

    private bool RefreshEditingSnapshot(DocumentSnapshot? snapshot)
    {
        if (!_editing || _snapshot is not { Document: TextDocument previous } old ||
            snapshot is not { Document: TextDocument current } || previous.Id != current.Id ||
            EditingHost?.CanEditFixedPage(snapshot) != true)
            return false;
        _editComposition?.Cancel();
        _tools.Guide.Close(focus: false);
        _editPoint = _committingCaret ?? (_editPoint is { } point ? WordTextEditing.RetainCaret(previous, current, point) : null);
        if (_committingCaret is null) _typingFormat = null;
        FinishTextDrag();
        // A character-only edit keeps source offsets stable. Rebind before the next frame so
        // a second command, caret move or keystroke acts on the same text during repagination.
        _multipleSelection = _formattingSelection is { } selected && ReferenceEquals(selected.Snapshot, old)
            ? new WordPageTextSelection(snapshot, selected.Ranges) : null;
        _selectionAnchor = _editPoint;
        _selectionFocus = null;
        _selectPageEdge = _editPoint is null;
        _trailingEdge = false;
        _lineEntryForward = null;
        if (_committingCaret is null) EndTyping();
        _layoutRequest.Cancel();
        _pageRequest.Cancel();
        _textLayout = null;
        _snapshot = snapshot;
        ReleasePreview();
        _restoredViewport = null;
        UpdateTextSelection();
        _ = LoadAsync(snapshot, _page, _editPoint, refreshEdit: true);
        return true;
    }

    private void RestoreEditCaret()
    {
        if (!_editing || _textLayout is not { } layout) return;
        var caret = _selectPageEdge ? layout.PageEdge(_trailingEdge, _preferredX) :
            _editPoint is not { } point ? layout.PageEdge(trailing: false) :
            _lineEntryForward is { } forward ? layout.EnterLine(point, forward) : layout.GetCaret(point);
        _selectPageEdge = false;
        _lineEntryForward = null;
        caret ??= layout.PageEdge(trailing: false);
        if (caret is null) return;
        _selectionAnchor ??= caret.Position;
        _editPoint = caret.Position;
        SetSelectionFocus(caret);
        ScrollToEditCaret();
        if (IsKeyboardFocused) FocusPageInput();
    }

    private bool ApplyText(string text, bool typing = false, bool softBreak = false, bool? deleteForward = null)
    {
        if (!_editing || _snapshot is not { Document: TextDocument doc } snapshot ||
            _editPoint is not { } focus || EditingHost is not { } host) return false;
        var anchor = _selectionAnchor ?? focus;
        try
        {
            var selection = _multipleSelection is { IsEmpty: false } multiple ? multiple : null;
            if (selection is null && deleteForward is { } forward && anchor == focus)
            {
                if (WordTextEditing.Adjacent(doc, focus, forward) is not { } other) return true;
                anchor = other;
            }
            var plan = selection is null
                ? WordTextEditing.Prepare(doc, anchor, focus, text, host.PageRevisionAuthor, softBreak, _typingFormat)
                : WordTextEditing.PrepareSelection(snapshot, selection, text, host.PageRevisionAuthor, softBreak);
            if (plan.Edit is null)
            {
                MoveEditCaret(plan.Caret, extend: false);
                return true;
            }

            string? undoGroup = null;
            if (typing && selection is null && anchor == focus && plan.Caret.ParagraphId == focus.ParagraphId)
            {
                var now = DateTime.UtcNow;
                if (_typingGroup == Guid.Empty || (now - _lastInput).TotalMilliseconds > 950)
                    _typingGroup = Guid.NewGuid();
                _lastInput = now;
                undoGroup = _typingGroup.ToString("N");
            }
            else EndTyping();

            _committingCaret = plan.Caret;
            try { return host.ApplyFixedPageEdit(snapshot, plan.Edit, undoGroup); }
            finally { _committingCaret = null; }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _tools.Message = error.Message;
            EndTyping();
            return false;
        }
    }

    private bool PageEditingKey(KeyEventArgs args)
    {
        if (!_editing || _pageInput?.IsKeyboardFocusWithin == true || _editPoint is not { } point) return false;
        var modifiers = args.KeyboardModifiers;
        bool control = (modifiers & ModifierKeys.Control) != 0;
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        if ((modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return false;
        if (control)
        {
            switch (args.Key)
            {
                case Key.A:
                    if (_snapshot is { Document: TextDocument document } && WordTextEditing.StoryEdges(document, point) is { } edges)
                    {
                        _multipleSelection = null;
                        _selectionAnchor = edges.First;
                        MoveEditCaret(edges.Last, extend: true);
                    }
                    return true;
                case Key.B:
                    _tools.Character.Bold.Execute(null);
                    return true;
                case Key.I:
                    _tools.Character.Italic.Execute(null);
                    return true;
                case Key.U:
                    _tools.Character.Underline.Execute(null);
                    return true;
                case Key.X:
                    if (CanCopySelection && CopySelectionToClipboard()) ApplyText("");
                    return true;
                case Key.V:
                    PastePageText();
                    return true;
                case Key.Z:
                case Key.Y:
                    EndTyping();
                    EditingHost?.MoveFixedPageHistory(args.Key == Key.Y || shift);
                    return true;
                case Key.Home:
                case Key.End:
                    if (_snapshot is { Document: TextDocument current } && WordTextEditing.StoryEdges(current, point) is { } limits)
                        MoveEditCaret(args.Key == Key.End ? limits.Last : limits.First, shift);
                    return true;
            }
        }
        switch (args.Key)
        {
            case Key.Back: ApplyText("", deleteForward: false); return true;
            case Key.Delete: ApplyText("", deleteForward: true); return true;
            case Key.Enter when !control: ApplyText("\n", softBreak: shift); return true;
            case Key.Left:
            case Key.Right:
            case Key.Up:
            case Key.Down:
            case Key.Home:
            case Key.End:
                MoveEditCaret(args.Key, shift);
                return true;
            case Key.PageUp:
            case Key.PageDown:
                NavigateWhileEditing(_page + (args.Key == Key.PageDown ? 1 : -1), shift, trailing: false);
                return true;
            default: return false;
        }
    }

    private void PastePageText()
    {
        try
        {
            if (EditingHost?.TryPasteFixedPageChart(this) == true || EditingHost?.TryPasteFixedPageShape(this) == true) return;
            if (Clipboard.GetText() is { Length: > 0 } text) ApplyText(text);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { _tools.Message = error.Message; }
    }

    private void MoveEditCaret(Key key, bool extend)
    {
        if (_editPoint is not { } point || _snapshot is not { Document: TextDocument document }) return;
        bool forward = key is Key.Right or Key.Down or Key.End;
        bool vertical = key is Key.Up or Key.Down;
        if (!extend && _multipleSelection is { IsEmpty: false } selection && key is Key.Left or Key.Right)
        {
            MoveEditCaret(forward ? selection.Ranges[^1].End : selection.Ranges[0].Start, extend: false);
            return;
        }
        if (!extend && _selectionAnchor is { } anchor && anchor != point && _textLayout is { } order &&
            key is Key.Left or Key.Right)
        {
            var (start, end) = order.InDocumentOrder(anchor, point);
            if (order.SingleLineSelectionEdge(start, end, right: forward) is { } edge)
                MoveEditCaret(edge, extend: false, keepX: false);
            else
                MoveEditCaret(forward ? end : start, extend: false);
            return;
        }

        var visual = _selectionFocus;
        if (vertical && visual is not null) _preferredX ??= visual.Bounds.X;
        if (visual is not null && _textLayout is { } layout)
        {
            var movement = key switch
            {
                Key.Home => WordCaretMovement.LineStart,
                Key.End => WordCaretMovement.LineEnd,
                Key.Up => WordCaretMovement.Up,
                Key.Down => WordCaretMovement.Down,
                Key.Left => WordCaretMovement.Left,
                Key.Right => WordCaretMovement.Right,
                _ => throw new ArgumentOutOfRangeException(nameof(key))
            };
            var moved = layout.MoveCaret(visual, movement, _preferredX);
            if (moved is { } caret)
            {
                MoveEditCaret(caret, extend, vertical);
                return;
            }
            if (key is Key.Left or Key.Right)
            {
                if (layout.AdjacentLine(visual, right: forward) is { } adjacent)
                    MoveEditCaret(adjacent.Position, extend, adjacent.Forward);
                return;
            }
        }
        if (vertical)
            NavigateWhileEditing(_page + (forward ? 1 : -1), extend, trailing: !forward);
        else if (key is Key.Left or Key.Right && WordTextEditing.Adjacent(document, point, forward) is { } next)
            MoveEditCaret(next, extend);
    }

    private void MoveEditCaret(TextRangePoint point, bool extend, bool? enterForward = null)
    {
        if (_snapshot is not { } snapshot) return;
        var target = enterForward is { } forward ? _textLayout?.EnterLine(point, forward) : _textLayout?.GetCaret(point);
        if (target is { } visible)
        {
            MoveEditCaret(visible, extend, keepX: false);
            return;
        }
        BeginCaretMove(point, extend, keepX: false);
        _selectPageEdge = false;
        _lineEntryForward = enterForward;
        _ = LoadAsync(snapshot, _page, point, refreshEdit: true);
    }

    private void MoveEditCaret(WordPageCaret caret, bool extend, bool keepX)
    {
        BeginCaretMove(caret.Position, extend, keepX);
        SetSelectionFocus(caret);
        UpdateTextSelection();
        ScrollToEditCaret();
    }

    private void BeginCaretMove(TextRangePoint point, bool extend, bool keepX)
    {
        if (!extend) _selectionAnchor = point;
        else if (_multipleSelection is { IsEmpty: false }) _selectionAnchor = _editPoint ?? point;
        else _selectionAnchor ??= _editPoint ?? point;
        _multipleSelection = null;
        _typingFormat = null;
        _editPoint = point;
        _lineEntryForward = null;
        _typingGroup = Guid.Empty;
        if (!keepX) _preferredX = null;
    }

    private void BrowsePage(int page)
    {
        if (_editing) NavigateWhileEditing(page, extend: false, trailing: false, preserveSelection: true);
        else Navigate(page);
    }

    private void NavigateWhileEditing(int page, bool extend, bool trailing, bool preserveSelection = false)
    {
        if (page < 0 || page >= PageCount || page == _page) return;
        _editComposition?.Cancel();
        _multipleSelection = preserveSelection && _textLayout is { } layout ? ActiveSelection(layout) : null;
        _typingFormat = null;
        if (!extend) _selectionAnchor = null;
        _editPoint = null;
        _selectionFocus = null;
        _selectPageEdge = true;
        _trailingEdge = trailing;
        _typingGroup = Guid.Empty;
        Navigate(page);
        Focus();
    }

    private void UpdateEditInput()
    {
        if (!_editing || _textLayout is not { } layout || layout.PageNumber != _page + 1 ||
            _selectionFocus is not { } visual || _focusPage != _page || visual.Position != _editPoint) return;
        double x = visual.Bounds.X * _tools.PageWidth / layout.Bounds.Width;
        double y = visual.Bounds.Y * _tools.PageHeight / layout.Bounds.Height;
        double height = visual.Bounds.Height * _tools.PageHeight / layout.Bounds.Height;
        _tools.InputX = Math.Clamp(x, 0, Math.Max(0, _tools.PageWidth - 1));
        _tools.InputY = Math.Max(0, y);
        _tools.InputWidth = Math.Clamp(_tools.PageWidth - x, 24, 360);
        _tools.InputHeight = Math.Max(18, height + 2);
        _tools.InputFontSize = Math.Clamp(height * .81, 10, 84);
        _editComposition?.QueuePlacement();
    }

    private void ScrollToEditCaret()
    {
        if (!_editing || _scroll is not { ViewportHeight: > 0 } scroll || _pageImage is not { ActualHeight: > 0 } image)
            return;
        var point = image.TranslatePoint(new Point(_tools.InputX, _tools.InputY), scroll);
        if (point.Y < 12) scroll.ScrollToVerticalOffset(Math.Max(0, scroll.VerticalOffset + point.Y - 20));
        else if (point.Y + _tools.InputHeight > scroll.ViewportHeight - 12)
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + point.Y + _tools.InputHeight - scroll.ViewportHeight + 20);
        if (point.X < 12) scroll.ScrollToHorizontalOffset(Math.Max(0, scroll.HorizontalOffset + point.X - 20));
        else if (point.X > scroll.ViewportWidth - 20)
            scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset + point.X - scroll.ViewportWidth + 28);
    }
}
