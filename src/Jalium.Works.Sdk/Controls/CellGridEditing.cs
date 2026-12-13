using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

internal readonly record struct GridEditText(string Text, int SelectionStart, int SelectionLength, int CaretIndex)
{
    internal static GridEditText AtEnd(string text) => new(text, text.Length, 0, text.Length);
    internal static GridEditText From(TextBox field) => new(field.Text,
        field.SelectionLength == 0 ? field.CaretIndex : field.SelectionStart, field.SelectionLength, field.CaretIndex);

    internal void SelectIn(TextBox field)
    {
        field.Select(SelectionStart, SelectionLength);
        field.CaretIndex = CaretIndex;
    }
}

internal interface ICellGridEditHost
{
    GridEditText? Begin(CellGrid grid, string? initial);
    void Update(CellGrid grid, GridEditText text);
    bool TryCommit(CellGrid grid);
    bool Cancel(CellGrid grid);
    bool FocusFormula(CellGrid grid);
    bool IsPendingFunction(WorkbookCalculation calculation, Worksheet sheet, CellAddress address);
}

[TemplatePart(Name = "PART_InlineEditor", Type = typeof(TextBox))]
public partial class CellGrid
{
    private TextBox? _input;
    private EditorComposition? _inputComposition;
    private CellAddress _editAddress;
    private bool _editing, _openingEditor;

    internal ICellGridEditHost? EditHost { get; set; }
    internal bool IsComposing => _editing && _inputComposition?.IsComposing == true;
    internal bool HasPendingEditorInput => _editing;

    private void BindInlineEditor()
    {
        _input = GetTemplateChild("PART_InlineEditor") as TextBox;
        if (_input is null) return;
        _inputComposition = new(_input);
        _inputComposition.Accepted += EditAccepted;
        _inputComposition.CaretMoved += EditCaretMoved;
        _input.PreviewKeyDown += EditKey;
        _input.LostFocus += EditFocusLost;
        _input.TextChanged += EditTextChanged;
        _input.SelectionChanged += EditSelectionChanged;
    }

    private void UnbindInlineEditor()
    {
        if (_input is null) return;
        CancelEditor();
        if (_inputComposition is not null)
        {
            _inputComposition.Accepted -= EditAccepted;
            _inputComposition.CaretMoved -= EditCaretMoved;
            _inputComposition.Dispose();
            _inputComposition = null;
        }
        _input.PreviewKeyDown -= EditKey;
        _input.LostFocus -= EditFocusLost;
        _input.TextChanged -= EditTextChanged;
        _input.SelectionChanged -= EditSelectionChanged;
        _input = null;
    }

    internal bool OpenEditor(string? initial = null)
    {
        if (!CanEditCell(_anchor) || _sheet is null || _input is not { } field || _editing ||
            _visibleRowCount == 0 || _visibleColumnCount == 0)
            return false;
        if (initial is null && !WorksheetProtectionPolicy.CanShowFormula(_sheet, _anchor))
            return false;

        GridEditText edit;
        if (EditHost is { } host)
        {
            if (host.Begin(this, initial) is not { } draft) return false;
            edit = draft;
            field.AcceptsReturn = true;
        }
        else
        {
            var cell = _sheet.Cells.GetValueOrDefault(_anchor);
            var text = initial ?? (cell is { IsFormula: true } ? PresentFormula(cell.Input, _anchor) : cell?.Input ?? "");
            edit = initial is null ? new(text, 0, text.Length, text.Length) : GridEditText.AtEnd(text);
        }

        EnsureVisible(_anchor);
        _editing = true;
        _editAddress = _anchor;
        _openingEditor = true;
        try
        {
            field.SetCurrentValue(TextBox.TextProperty, edit.Text);
            PositionInput();
            field.Visibility = Visibility.Visible;
            field.Focus();
            edit.SelectIn(field);
        }
        finally { _openingEditor = false; }
        return true;
    }

    internal bool CommitEditor()
    {
        if (EditHost is { } host) return host.TryCommit(this);
        EndEditor(commit: true);
        return true;
    }

    internal void CancelEditor() => EndEditor(commit: false);

    private void EndEditor(bool commit)
    {
        if (!_editing || _input is null) return;
        _editing = false;
        _inputComposition?.Cancel();
        var text = _input.Text;
        _input.Visibility = Visibility.Collapsed;
        if (commit) CellEdited?.Invoke(this, new GridCellEdit(_editAddress, text));
    }

    private void EditFocusLost(object sender, RoutedEventArgs e) => EndEditor(commit: EditHost is null);

    private void EditTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_inputComposition?.IsProvisional != true) PublishEditText(resize: true);
    }

    private void EditSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_inputComposition?.IsProvisional != true) PublishEditText(resize: false);
    }

    private void EditAccepted(object? sender, EventArgs e) => PublishEditText(resize: true);

    private void EditCaretMoved(object? sender, EventArgs e) => PublishEditText(resize: false);

    private void PublishEditText(bool resize)
    {
        if (!_editing || _openingEditor || _input is not { } field || EditHost is not { } host) return;
        host.Update(this, GridEditText.From(field));
        if (resize) PositionInput();
    }

    private void EditKey(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (IsComposing)
        {
            if (e.Key == Key.Escape) _inputComposition!.Cancel();
            if (e.Key is Key.Escape or Key.Enter or Key.Tab or Key.F2) e.Handled = true;
            return;
        }
        if (e.Key == Key.F2 && e.KeyboardModifiers == ModifierKeys.None && EditHost is { } host)
        {
            PublishEditText(resize: false);
            e.Handled = host.FocusFormula(this);
            return;
        }
        if (e.Key == Key.Enter && e.KeyboardModifiers == ModifierKeys.Alt && EditHost is not null) return;
        if (e.Key == Key.Escape)
        {
            CancelEditor();
            EditHost?.Cancel(this);
            Focus();
        }
        else if (e.Key is Key.Enter or Key.Tab)
        {
            if (CommitEditor()) MoveAfterEdit(e.Key, e.KeyboardModifiers);
        }
        else return;
        e.Handled = true;
    }

    internal void MoveAfterEdit(Key key, ModifierKeys modifiers)
    {
        int delta = (modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
        var next = key == Key.Enter ? MoveCell(_anchor, delta, 0) : MoveCell(_anchor, 0, delta);
        Select(next, next, scroll: true);
        Focus();
    }

    private void PositionInput()
    {
        if (_input is not { } field || _surface is not { } surface) return;
        var rect = EditorBounds();
        if (rect.IsEmpty) return;
        double width = _columns.CountBefore(_editAddress.Column) < FrozenColumns ? rect.Width : Math.Max(rect.Width, 150);
        width = Math.Max(1, Math.Min(width, surface.ActualWidth - rect.X));
        double height = rect.Height;
        if (EditHost is not null)
        {
            int lines = 1 + field.Text.AsSpan().Count('\n');
            if (lines > 1)
            {
                double textHeight = Math.Min(lines, 4) * Math.Ceiling(field.FontSize * 1.4) + field.Padding.Top + field.Padding.Bottom + 2;
                height = Math.Max(rect.Height, Math.Min(textHeight, surface.ActualHeight - rect.Y));
            }
        }
        bool moved = Canvas.GetLeft(field) != rect.X || Canvas.GetTop(field) != rect.Y ||
            field.Width != width || field.Height != height;
        Canvas.SetLeft(field, rect.X);
        Canvas.SetTop(field, rect.Y);
        field.Width = width;
        field.Height = height;
        if (moved) _inputComposition?.QueuePlacement();
    }
}
