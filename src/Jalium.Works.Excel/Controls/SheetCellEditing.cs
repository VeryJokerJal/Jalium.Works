using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

[TemplatePart(Name = "PART_Formula", Type = typeof(TextBox))]
public partial class ExcelEditor
{
    private TextBox? _formulaBox;
    private EditorComposition? _formulaComposition;
    private CellEditTarget? _formulaTarget;
    private CellDraft? _cellDraft;
    private string _formulaSource = "";
    private bool _presentingFormula, _formulaReadOnly;

    private bool HasComposition => _grid?.IsComposing == true || _formulaComposition?.IsComposing == true ||
        _cellRichTextPane?.IsComposing == true;

    private void BindFormulaBox()
    {
        _formulaBox = GetTemplateChild("PART_Formula") as TextBox;
        if (_formulaBox is not { } field) return;
        field.AcceptsReturn = true;
        _formulaComposition = new(field);
        _formulaComposition.Accepted += FormulaCompositionAccepted;
        _formulaComposition.CaretMoved += FormulaCaretMoved;
        field.PreviewKeyDown += FormulaKey;
        field.TextChanged += FormulaChanged;
        field.SelectionChanged += FormulaSelectionChanged;
    }

    private void UnbindFormulaBox()
    {
        if (_formulaBox is not { } field) return;
        field.PreviewKeyDown -= FormulaKey;
        field.TextChanged -= FormulaChanged;
        field.SelectionChanged -= FormulaSelectionChanged;
        if (_formulaComposition is not null)
        {
            _formulaComposition.Accepted -= FormulaCompositionAccepted;
            _formulaComposition.CaretMoved -= FormulaCaretMoved;
            _formulaComposition.Dispose();
            _formulaComposition = null;
        }
        _formulaBox = null;
    }

    private CellEditTarget CellTarget(Worksheet sheet, CellGrid grid) => new(sheet.Id, grid.Anchor,
        _panes.FirstOrDefault(pane => pane.Grid == grid)?.Kind ?? WorksheetPane.TopLeft,
        _tabSelection?.SelectedSheetIds ?? [sheet.Id]);

    private void UpdateFormulaTarget(Worksheet sheet, CellGrid grid, string text, bool readOnly)
    {
        var target = CellTarget(sheet, grid);
        if (_formulaTarget is not { } previous || !previous.Matches(target) || !grid.CanEditCell(grid.Anchor))
            ResetCellEdit();
        else if (readOnly) _formulaComposition?.Cancel();
        _formulaTarget = target;
        _formulaSource = text;
        _formulaReadOnly = readOnly;
        if (_formulaBox is { } field) field.IsReadOnly = readOnly;
        PresentCellDraft();
    }

    private void ClearFormulaTarget()
    {
        ResetCellEdit();
        _formulaTarget = null;
        _formulaSource = "";
        _formulaReadOnly = true;
        if (_formulaBox is { } field) field.IsReadOnly = true;
        PresentCellDraft();
    }

    private void PresentCellDraft()
    {
        var text = _formulaReadOnly ? _formulaSource : _cellDraft?.Buffer.Text ?? _formulaSource;
        _presentingFormula = true;
        try
        {
            _tools.Formula = text;
            if (_formulaBox is { } field && field.Text != text && _formulaComposition?.IsProvisional != true)
                field.SetCurrentValue(TextBox.TextProperty, text);
        }
        finally { _presentingFormula = false; }
        if (!ReviewFormula()) UpdateFormulaHint();
    }

    private void UpdateCellDraft(CellEditTarget target, GridEditText text)
    {
        if (_cellDraft is not { } draft || !draft.Target.Matches(target))
            _cellDraft = new(target, _formulaSource, text, ReferenceStyle);
        else if (draft.Buffer != text)
            _cellDraft = draft with { Buffer = text };
        PresentCellDraft();
    }

    private void FormulaChanged(object sender, TextChangedEventArgs e)
    {
        if (_formulaBox?.IsKeyboardFocused == true && _formulaComposition?.IsProvisional != true)
            CaptureFormulaDraft();
    }

    private void FormulaSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_cellDraft is not null && _formulaBox?.IsKeyboardFocused == true && _formulaComposition?.IsProvisional != true)
            CaptureFormulaDraft();
    }

    private void FormulaCompositionAccepted(object? sender, EventArgs e) => CaptureFormulaDraft();

    private void FormulaCaretMoved(object? sender, EventArgs e)
    {
        if (_cellDraft is not null) CaptureFormulaDraft();
    }

    private void CaptureFormulaDraft()
    {
        if (!_presentingFormula && _formulaBox is { IsReadOnly: false } field && _formulaTarget is { } target)
            UpdateCellDraft(target, GridEditText.From(field));
    }

    GridEditText? ICellGridEditHost.Begin(CellGrid grid, string? initial)
    {
        if (_grid != grid || _formulaTarget is not { } target || HasComposition ||
            _tools.Validation.AcceptReviewVisibility == Visibility.Visible)
            return null;
        var edit = initial is not null ? GridEditText.AtEnd(initial) : _cellDraft?.Buffer ?? GridEditText.AtEnd(_formulaSource);
        UpdateCellDraft(target, edit);
        return edit;
    }

    void ICellGridEditHost.Update(CellGrid grid, GridEditText text)
    {
        if (_grid == grid && _formulaTarget is { } target) UpdateCellDraft(target, text);
    }

    bool ICellGridEditHost.TryCommit(CellGrid grid) => _updatingPanes || _grid != grid || TryCommitPendingInput();

    bool ICellGridEditHost.Cancel(CellGrid grid)
    {
        if (_grid != grid || _cellDraft is null) return false;
        ResetCellEdit();
        PresentCellDraft();
        return true;
    }

    bool ICellGridEditHost.FocusFormula(CellGrid grid)
    {
        if (_grid != grid || _formulaBox is not { IsReadOnly: false } field || _cellDraft is not { } draft)
            return false;
        if (!field.Focus()) return false;
        draft.Buffer.SelectIn(field);
        CaptureFormulaDraft();
        return true;
    }

    private void ResetCellEdit()
    {
        _grid?.CancelEditor();
        _formulaComposition?.Cancel();
        _cellDraft = null;
        _tools.FormulaHint.Update(null);
        _tools.FormulaDiagnostic.Show("", null);
    }

    public override bool HasPendingInput => _cellDraft is not null || HasComposition || _tools.RichCells.Dirty ||
        _panes.Any(pane => pane.Grid.HasPendingEditorInput);

    public override void CommitPendingInput() => TryCommitPendingInput();

    public override bool TryCommitPendingInput()
    {
        if (HasComposition)
        {
            Report?.Invoke("请先确认或取消当前的输入法选词。");
            return false;
        }
        return CommitCellDraft() && _tools.RichCells.ApplyDraft();
    }

    private bool CommitCellDraft(bool keepFormula = false)
    {
        if (HasComposition || _tools.Validation.AcceptReviewVisibility == Visibility.Visible) return false;
        if (_cellDraft is not { } draft)
        {
            _grid?.CancelEditor();
            return true;
        }
        if (!keepFormula && draft.Buffer.Text != draft.Original && ReviewFormula(submitting: true))
            return false;
        _cellDraft = null;
        if (draft.Buffer.Text != draft.Original && _grid is { } grid && ActiveSheet is { } sheet &&
            draft.Target.Matches(CellTarget(sheet, grid)) && grid.CanEditCell(draft.Target.Address) &&
            !SetInput(draft.Target.Address, draft.Buffer.Text, referenceStyle: draft.ReferenceStyle))
        {
            _cellDraft = draft;
            PresentCellDraft();
            return false;
        }
        _grid?.CancelEditor();
        PresentCellDraft();
        return _tools.Validation.AcceptReviewVisibility != Visibility.Visible;
    }

    private void FormulaKey(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (_formulaComposition?.IsComposing == true)
        {
            if (e.Key == Key.Escape) _formulaComposition.Cancel();
            if (e.Key is Key.Escape or Key.Enter or Key.Tab or Key.F2) e.Handled = true;
            return;
        }
        if (e.Key == Key.F2 && e.KeyboardModifiers == ModifierKeys.Control && _tools.FormulaDiagnostic.Issue is not null)
        {
            LocateFormulaError();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F2 && e.KeyboardModifiers == ModifierKeys.None && _formulaBox is { IsReadOnly: false })
        {
            CaptureFormulaDraft();
            e.Handled = _grid?.OpenEditor() == true;
            return;
        }
        if (e.Key == Key.Enter && e.KeyboardModifiers == ModifierKeys.Alt) return;
        if (e.Key == Key.Escape)
        {
            ResetCellEdit();
            PresentCellDraft();
            Activate();
        }
        else if (e.Key == Key.Enter && (e.KeyboardModifiers & (ModifierKeys.Control | ModifierKeys.Shift)) ==
            (ModifierKeys.Control | ModifierKeys.Shift) && _formulaBox is { IsReadOnly: false } field)
        {
            var formula = field.Text;
            ResetCellEdit();
            _tools.ArrayFormulas.ApplyFromFormulaBar(formula);
            UpdateSelection();
            Activate();
        }
        else if (e.Key == Key.Enter || e.Key == Key.Tab && _cellDraft is not null)
        {
            bool editing = _cellDraft is not null;
            if (TryCommitPendingInput())
            {
                if (editing) _grid?.MoveAfterEdit(e.Key, e.KeyboardModifiers);
                else Activate();
            }
        }
        else return;
        e.Handled = true;
    }

    private readonly record struct CellEditTarget(Guid Sheet, CellAddress Address, WorksheetPane Pane, ImmutableArray<Guid> Group)
    {
        internal bool Matches(CellEditTarget other) =>
            Sheet == other.Sheet && Address == other.Address && Pane == other.Pane && Group.SequenceEqual(other.Group);
    }

    private sealed record CellDraft(CellEditTarget Target, string Original, GridEditText Buffer, WorkbookReferenceStyle ReferenceStyle);
}
