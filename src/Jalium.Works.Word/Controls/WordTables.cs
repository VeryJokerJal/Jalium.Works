using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Word;

public sealed partial class WordTables : Control
{
    private readonly TableModel _model;
    private WordEditor? _editor;
    private TextDocument? _document;
    private TextTableHierarchy? _hierarchy;
    private CellGrid? _grid;
    private CancellationTokenSource? _widthRequest;
    private ImmutableArray<double> _fittedWidths;
    private Guid _selected;

    static WordTables() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordTables), new FrameworkPropertyMetadata(typeof(WordTables)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableTab))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableStyleTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableStyleChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableLookOption))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableBorderTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableSortTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableSortKeyEditor))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableFormulaTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TablePositionTools))]
    public WordTables()
    {
        _model = new TableModel(this);
        DataContext = _model;
    }

    public override void OnApplyTemplate()
    {
        _widthRequest?.Cancel();
        if (_grid is not null)
        {
            _grid.CellEdited -= CellEdited;
            _grid.ClearRequested -= ClearCell;
            _grid.CopyRequested -= CopyTableRequested;
            _grid.Selected -= SelectionChanged;
        }
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_TableSurface") is FrameworkElement surface)
            surface.DataContext = _model;
        _grid = GetTemplateChild("PART_TableGrid") as CellGrid;
        if (_grid is not null)
        {
            _grid.CellEdited += CellEdited;
            _grid.ClearRequested += ClearCell;
            _grid.CopyRequested += CopyTableRequested;
            _grid.Selected += SelectionChanged;
            _grid.Zoom = .87;
            RefreshGrid(reset: true);
            UpdateToolbar();
        }
    }

    internal bool HasPendingInput => _grid?.HasPendingEditorInput == true;
    internal void Commit() => _grid?.CommitEditor();

    private TextTable? Current => _document?.Tables.FirstOrDefault(table => table.Id == _selected);
    private bool CanEdit => _editor?.Session is { IsReadOnly: false };

    private void CopyTableRequested(object? sender, EventArgs e) => CopyTable();

    private void CopyTable()
    {
        Commit();
        if (Current is not { } table || _editor?.Session?.Snapshot.Document is not TextDocument document) return;
        try
        {
            WorksClipboardHost.CopyTable(WordSdk.CopyTable(document, table.Id));
            _editor.Report?.Invoke("已复制正文表格。");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _editor.Report?.Invoke(error.Message);
        }
    }

    internal void Update(WordEditor editor, TextDocument document)
    {
        var old = Current;
        var previousParent = old is null ? null : _hierarchy?.ParentOf(old);
        var previousDocument = _document;
        _editor = editor;
        _document = document;
        if (previousDocument is null || previousDocument.Tables != document.Tables) _hierarchy = new(document.Tables);
        var roots = _hierarchy!.Roots.ToArray();
        if (Current is null)
            _selected = previousParent is { } parent && document.Tables.Any(table => table.Id == parent.Table.Id)
                ? parent.Table.Id : roots.FirstOrDefault()?.Id ?? Guid.Empty;
        if (!_model.Tabs.Select(tab => tab.Id).SequenceEqual(roots.Select(table => table.Id)))
        {
            _model.Tabs.Clear();
            for (int i = 0; i < roots.Length; i++)
            {
                var id = roots[i].Id;
                _model.Tabs.Add(new TableTab(id, $"表格 {i + 1}", () => Select(id)));
            }
        }
        if (!ReferenceEquals(old, Current) || previousDocument?.TableStyles != document.TableStyles || previousDocument?.Styles != document.Styles)
            RefreshGrid(reset: old?.Id != _selected);
        else if (!ReferenceEquals(previousDocument, document) && Current is { } table && _grid is { } grid)
            RequestColumnWidths(document, table, grid);
        UpdateToolbar();
    }

    internal void ClearDocument()
    {
        _editor = null;
        _document = null;
        _hierarchy = null;
        _selected = Guid.Empty;
        _model.Tabs.Clear();
        RefreshGrid(reset: true);
        UpdateToolbar();
    }

    internal void Select(Guid id)
    {
        if (_selected == id || _document?.Tables.Any(table => table.Id == id) != true)
            return;
        Commit();
        _selected = id;
        RefreshGrid(reset: true);
        UpdateToolbar();
    }

    internal bool FocusInlineCell(WordInlineTableCell target) => SelectInlineCell(target, focus: true);

    internal bool SelectInlineCell(WordInlineTableCell target, bool focus)
    {
        Commit();
        if (_document?.Tables.FirstOrDefault(table => table.Id == target.TableId) is not { } table ||
            WordTableStructure.LocateCell(table, target.CellId, target.Address) is not { } owner)
            return false;
        var address = owner.Range.Start;

        return SelectRange(table.Id, new(address, address), focus);
    }

    internal bool SelectRange(Guid tableId, CellRange range, bool focus)
    {
        Select(tableId);
        if (Current?.Id != tableId) return false;
        if (_grid is null) ApplyTemplate();
        if (_grid is not { } grid) return false;
        grid.Select(range.Start, range.End, scroll: false);
        var anchor = grid.Anchor;
        var selection = grid.Selection;
        grid.ScrollSelectionCellIntoView(anchor);
        _editor?.TrackInlineTableSelection(tableId, anchor);
        if (focus && !grid.Focus())
            Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(_grid, grid) && IsVisible && Current?.Id == tableId &&
                    grid.Anchor == anchor && grid.Selection == selection)
                    grid.Focus();
            });
        return true;
    }

    private void RefreshGrid(bool reset)
    {
        if (_grid is null)
            return;
        _widthRequest?.Cancel();
        _widthRequest = null;
        _fittedWidths = default;
        if (Current is not { } table)
        {
            _grid.SetSheet(null, null, true, 1, 1);
            return;
        }
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        var merges = ImmutableArray.CreateBuilder<WorksheetMerge>();
        var tableStyle = new TextTableStyleResolver(_document?.TableStyles).ForTable(table);
        var paragraphStyles = new TextStyleResolver(_document?.Styles);
        foreach (var slot in new TextTableGrid(table).Owners())
        {
            bool header = table.Rows[slot.Row].Header;
            var cell = slot.Cell;
            var look = tableStyle.Resolve(slot);
            var paragraph = cell.Paragraphs.FirstOrDefault(para => para.Runs.Any(run => run.Text.Length > 0)) ?? cell.Paragraphs[0];
            var inherited = paragraphStyles.ForParagraph(paragraph, look.Text);
            var direct = paragraph.Runs.FirstOrDefault(run => run.Text.Length > 0)?.Format ?? new TextFormat();
            var ink = paragraphStyles.EffectiveRun(direct, inherited with { Bold = inherited.Bold ?? header });
            var color = ink.Color;
            if (color?.Length != 7) color = null;
            cells[slot.Range.Start] = new(WordTableStructure.CellText(cell), CellValueKind.Text,
                new(Bold: ink.Bold, Color: color, Fill: look.Fill == TextTableStyleResolver.AutoFill ? null : look.Fill,
                    Italic: ink.Italic));
            if (slot.Range.Count > 1) merges.Add(new(slot.Cell.Id, slot.Range));
        }
        var sheet = new Worksheet(table.Id, "Table", cells.ToImmutable()) { Merges = merges.ToImmutable() };
        _grid.SetSheet(sheet, new WorkbookCalculation(new WorkbookDocument(table.Id, [sheet])), !CanEdit, table.Rows.Length,
            table.ColumnWidths.Length, table.ColumnWidths, clipCellText: true);
        if (reset)
            _grid.Restore(default);
        RequestColumnWidths(_document!, table, _grid);
    }

    private void RequestColumnWidths(TextDocument document, TextTable table, CellGrid grid)
    {
        if (!WordTableStructure.UsesFittedColumns(table)) return;
        _widthRequest?.Cancel();
        var request = _widthRequest = new();
        _ = RefreshColumnWidthsAsync(document, table, grid, request);
    }

    private async Task RefreshColumnWidthsAsync(TextDocument document, TextTable table, CellGrid grid, CancellationTokenSource request)
    {
        try
        {
            var widths = await Task.Run(() => DocumentOutput.MeasureWordTableColumns(document, table, cancellationToken: request.Token), request.Token);
            if (!IsCurrent()) return;
            _fittedWidths = widths;
            grid.SetColumnWidths(widths);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!IsCurrent()) return;
            _fittedWidths = table.ColumnWidths;
            grid.SetColumnWidths(_fittedWidths);
            _editor?.Report?.Invoke(error.Message);
        }
        finally
        {
            if (ReferenceEquals(_widthRequest, request))
            {
                _widthRequest = null;
                _model.RefreshWidths();
            }
            request.Dispose();
        }

        bool IsCurrent() => ReferenceEquals(_widthRequest, request) && !request.IsCancellationRequested &&
            ReferenceEquals(document, _document) && ReferenceEquals(table, Current) && ReferenceEquals(grid, _grid);
    }

    private void UpdateToolbar()
    {
        var root = Current;
        while (root is not null && _hierarchy?.ParentOf(root) is { } parent) root = parent.Table;
        foreach (var tab in _model.Tabs) tab.IsCurrent = tab.Id == root?.Id;
        _model.Refresh();
    }

    private void SelectionChanged(object? sender, EventArgs e)
    {
        _model.Refresh();
        if (_grid is { } grid && Current is { } table)
            _editor?.TrackInlineTableSelection(table.Id, grid.Anchor);
    }

    private void BookmarkSelection()
    {
        if (_editor is not { } editor || !editor.TryCommitPendingInput() || Current is not { } table || _grid is not { } grid ||
            editor.Session?.Snapshot is not { } snapshot) return;
        if (!ReferenceEquals(snapshot.Document, _document))
        {
            editor.Report?.Invoke("表格已变化，请重新选定范围。");
            return;
        }
        editor.StartTableBookmark(table.Id, grid.Selection, snapshot);
    }

    private long SelectedCellCount => _grid?.Selection.Count ?? 0;
    private long ActiveMergeCount => _grid is { Sheet: { } sheet } grid ? sheet.MergeAt(grid.Anchor)?.Range.Count ?? 1 : 0;
    private bool CanMerge => CanEdit && SelectedCellCount > ActiveMergeCount;
    private bool CanSplit => CanEdit && ActiveMergeCount > 1 && SelectedCellCount == ActiveMergeCount;

    private void MergeCells()
    {
        Commit();
        if (CanMerge && _grid is { } grid)
            Apply(table => WordTableStructure.Merge(_document!, table, grid.Selection));
    }

    private void SplitCell()
    {
        Commit();
        if (CanSplit && _grid is { } grid)
        {
            var address = grid.Anchor;
            if (Apply(table => WordTableStructure.Split(table, address)))
                grid.Select(address, address, scroll: true);
        }
    }

    private void ChangeAxis(bool rows, bool insert)
    {
        Commit();
        if (_grid is not { } grid || Current is not { } current) return;
        var anchor = grid.Anchor;
        int index = (rows ? anchor.Row : anchor.Column) + (insert ? 1 : 0);
        TextTableColumnChange? columnChange = rows ? null : new(current.Id, index, insert);
        if (Apply(table => WordTableStructure.ChangeAxis(table, index, rows, insert), columnChange) && insert)
        {
            var target = rows ? new CellAddress(index, anchor.Column) : new CellAddress(anchor.Row, index);
            grid.Select(target, target, scroll: true);
        }
    }

    private void SetWidth()
    {
        if (!CanSetFixedWidth || !TryWidth(_model.WidthPoints, out double points)) return;
        Commit();
        if (_grid is { } grid)
            Apply(table => WordTableStructure.SetColumnWidth(table, grid.Anchor.Column, points, () => CurrentWidths(table)));
    }

    private bool CanSetFixedWidth => CanEdit && Current is { } table &&
        (!WordTableStructure.UsesFittedColumns(table) || _widthRequest is null && !_fittedWidths.IsDefaultOrEmpty);

    private void SetLayout(TextTableLayout layout, TextTablePreferredWidth? preferredWidth = null)
    {
        Commit();
        Apply(table => WordTableStructure.SetLayout(table, layout, preferredWidth, () => CurrentWidths(table)));
    }

    private ImmutableArray<double> CurrentWidths(TextTable table) => _widthRequest is null && !_fittedWidths.IsDefault
        ? _fittedWidths : DocumentOutput.MeasureWordTableColumns(_document!, table);

    private void SetHeaderRows()
    {
        if (!_model.TryHeaderRows(out int count)) return;
        Commit();
        Apply(table => WordTablePagination.SetHeaderRows(table, count));
    }

    private bool RowsKeptTogether
    {
        get
        {
            if (Current is not { } table || _grid is not { } grid || grid.Selection.Bottom >= table.Rows.Length) return false;
            var appearance = new TextTableStyleResolver(_document?.TableStyles).ForTable(table);
            var cells = new TextTableGrid(table);
            return Enumerable.Range(grid.Selection.Top, grid.Selection.Bottom - grid.Selection.Top + 1)
                .All(row => appearance.KeepsRowTogether(cells.Row(row).First()));
        }
    }

    private void ToggleRowPagination()
    {
        Commit();
        if (_grid is { } grid)
            Apply(table => WordTablePagination.SetRowKeepTogether(table, grid.Selection.Top, grid.Selection.Bottom, !RowsKeptTogether));
    }

    private IEnumerable<TextTableSlot> SelectedRowStarts(TextTable table)
    {
        if (_grid is not { } grid || grid.Selection.Bottom >= table.Rows.Length) yield break;
        var cells = new TextTableGrid(table);
        for (int row = grid.Selection.Top; row <= grid.Selection.Bottom; row++)
        {
            var first = cells.Row(row).First();
            if (first.IsOwner && !first.Cell.Paragraphs.IsEmpty) yield return first;
        }
    }

    private bool CanSetRowParagraphRules => CanEdit && Current is { ParentCellId: null } table && SelectedRowStarts(table).Any();

    private bool RowParagraphRulesAreSet(Func<TextParagraphPagination, bool> rule)
    {
        if (Current is not { ParentCellId: null } table || _document is not { } document) return false;
        var appearance = new TextTableStyleResolver(document.TableStyles).ForTable(table);
        var styles = new TextStyleResolver(document.Styles);
        bool found = false;
        foreach (var first in SelectedRowStarts(table))
        {
            found = true;
            if (!rule(TextParagraphPagination.ForTableRow(styles, appearance, first))) return false;
        }
        return found;
    }

    private void ToggleRowParagraphRule(bool keepWithNext)
    {
        Commit();
        if (!CanSetRowParagraphRules || _grid is not { } grid) return;
        bool enabled = !RowParagraphRulesAreSet(rules => keepWithNext ? rules.KeepWithNext == true : rules.PageBreakBefore == true);
        Apply(table => WordTablePagination.SetRowParagraphPagination(table, grid.Selection.Top, grid.Selection.Bottom,
            rules => keepWithNext ? rules with { KeepWithNext = enabled } : rules with { PageBreakBefore = enabled }));
    }

    private void SetVerticalAlignment(TextTableVerticalAlignment alignment)
    {
        Commit();
        if (_grid is { } grid) Apply(table => WordTablePagination.SetVerticalAlignment(table, grid.Selection, alignment));
    }

    private void SetMargins()
    {
        if (!_model.TryMargins(out var margins)) return;
        Commit();
        if (_grid is { } grid)
            Apply(table => WordTablePagination.SetMargins(table, grid.Selection, margins));
    }

    private void RemoveTable()
    {
        Commit();
        if (CanEdit && Current is { } table)
            _editor!.ChangeTables(WordTableStructure.RemoveTable(_document!, table));
    }

    private TextTableOwner? ContainingCell => Current is { } table ? _hierarchy?.ParentOf(table) : null;

    private TextTableCell? SelectedCell => Current is { } table && _grid is { } grid &&
        grid.Anchor.Row < table.Rows.Length && grid.Anchor.Column < table.ColumnWidths.Length
        ? new TextTableGrid(table).Resolve(grid.Anchor).Cell : null;

    private bool CanInsertChild => CanEdit && _grid is not null && Current is { } table && _document!.Tables.Length < TextTableHierarchy.MaximumTables &&
        _hierarchy!.Depth(table) < TextTableHierarchy.MaximumDepth;

    private void InsertChild()
    {
        Commit();
        if (!CanInsertChild || Current is not { } table || SelectedCell is not { } cell) return;
        try
        {
            var child = WordTableStructure.CreateNestedTable(Guid.NewGuid(), _document!, table, _grid!.Anchor, 2, 2, cell.Paragraphs[^1].Id);
            if (_editor!.ChangeTables(_document!.Tables.Add(child))) Select(child.Id);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { _editor?.Report?.Invoke(error.Message); }
    }

    private void SelectParent()
    {
        if (ContainingCell is not { } parent) return;
        Select(parent.Table.Id);
        var address = parent.Slot.Range.Start;
        _grid?.Select(address, address, scroll: true);
    }

    private string TablePath()
    {
        if (_grid is not { } grid || Current is not { } table) return "";
        if (ContainingCell is null) return $"单元格 {grid.Anchor}";
        var path = new List<string>();
        while (_hierarchy?.ParentOf(table) is { } parent)
        {
            int number = _hierarchy.TablesInCell(parent.Slot.Cell).TakeWhile(child => child.Id != table.Id).Count() + 1;
            path.Add($"{parent.Slot.Range.Start} · 子表格 {number}");
            table = parent.Table;
        }
        path.Add(_model.Tabs.FirstOrDefault(tab => tab.Id == table.Id)?.Name ?? "正文表格");
        path.Reverse();
        return string.Join(" › ", path);
    }

    private bool Apply(Func<TextTable, TextTable> change, TextTableColumnChange? columnChange = null)
    {
        if (!CanEdit || Current is not { } table) return false;
        try
        {
            var replacement = change(table);
            return !ReferenceEquals(table, replacement) &&
                _editor!.ChangeTables(WordTableStructure.ReplaceTable(_document!, table, replacement), columnChange);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _editor?.Report?.Invoke(error.Message);
            return false;
        }
    }

    private void CellEdited(object? sender, GridCellEdit e) =>
        Apply(table => WordTableStructure.EditText(table, e.Address, e.Text));
    private void ClearCell(object? sender, EventArgs e)
    {
        if (_grid is { } grid && SelectedCellCount == ActiveMergeCount)
            Apply(table => WordTableStructure.EditText(table, grid.Anchor, ""));
    }

    private static bool TryWidth(string text, out double width) => TryPoints(text, out width) && width >= 1;

    private static bool TryPoints(string text, out double points) =>
        (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out points) ||
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out points)) && points is >= 0 and <= 14_400;

    private sealed class TableModel : Bindable
    {
        private readonly WordTables _owner;
        private string _widthPoints = "";
        private bool _layoutOpen;
        private string _headerRows = "0";
        private string _leftMargin = "", _topMargin = "", _rightMargin = "", _bottomMargin = "";
        private TextTableVerticalAlignment? _alignment;

        internal TableModel(WordTables owner)
        {
            _owner = owner;
            Styles = new(owner, CloseBordersAndLayout);
            Borders = new(owner, CloseStylesAndLayout);
            Sorting = new(owner, OpenSorting);
            Formulas = new(owner, OpenFormulas);
            Positioning = new(owner, OpenPositioning);
            CopyCommand = new(owner.CopyTable, () => owner.Current is not null);
            BookmarkSelectionCommand = new(owner.BookmarkSelection, () => owner.CanEdit && owner.Current is not null && owner._grid is not null);
            MergeCommand = new(owner.MergeCells, () => owner.CanMerge);
            SplitCommand = new(owner.SplitCell, () => owner.CanSplit);
            AddRowCommand = new(() => owner.ChangeAxis(rows: true, insert: true), () => owner.CanEdit && owner.Current?.Rows.Length < 12_000);
            RemoveRowCommand = new(() => owner.ChangeAxis(rows: true, insert: false), () => owner.CanEdit && owner.Current?.Rows.Length > 1);
            AddColumnCommand = new(() => owner.ChangeAxis(rows: false, insert: true), () => owner.CanEdit && owner.Current?.ColumnWidths.Length < 63);
            RemoveColumnCommand = new(() => owner.ChangeAxis(rows: false, insert: false), () => owner.CanEdit && owner.Current?.ColumnWidths.Length > 1);
            RemoveTableCommand = new(owner.RemoveTable, () => owner.CanEdit && owner.Current is not null);
            InsertChildCommand = new(owner.InsertChild, () => owner.CanInsertChild);
            ParentCommand = new(owner.SelectParent, () => owner.ContainingCell is not null);
            ApplyWidthCommand = new(owner.SetWidth, () => owner.CanSetFixedWidth && TryWidth(WidthPoints, out _));
            FixedColumnsCommand = new(() => owner.SetLayout(TextTableLayout.Fixed), () => owner.CanSetFixedWidth);
            FitContentsCommand = new(() => owner.SetLayout(TextTableLayout.AutoFit), () => CanApply);
            FitColumnCommand = new(() => owner.SetLayout(TextTableLayout.AutoFit, new(TextTableWidthUnit.Percent, 100)), () => CanApply);
            LayoutCommand = new(() => LayoutOpen = !LayoutOpen, () => owner.Current is not null);
            ApplyHeaderRowsCommand = new(owner.SetHeaderRows, () => CanApply && TryHeaderRows(out _));
            KeepRowsCommand = new(owner.ToggleRowPagination, () => CanApply);
            KeepRowsWithNextCommand = new(() => owner.ToggleRowParagraphRule(keepWithNext: true), () => owner.CanSetRowParagraphRules);
            BreakBeforeRowsCommand = new(() => owner.ToggleRowParagraphRule(keepWithNext: false), () => owner.CanSetRowParagraphRules);
            AlignTopCommand = new(() => owner.SetVerticalAlignment(TextTableVerticalAlignment.Top), () => CanApply);
            AlignCenterCommand = new(() => owner.SetVerticalAlignment(TextTableVerticalAlignment.Center), () => CanApply);
            AlignBottomCommand = new(() => owner.SetVerticalAlignment(TextTableVerticalAlignment.Bottom), () => CanApply);
            ApplyMarginsCommand = new(owner.SetMargins, () => CanApply && TryMargins(out _));
        }
        public ObservableCollection<TableTab> Tabs { get; } = [];
        public ObservableCollection<TableTab> ChildTabs { get; } = [];
        public WorksCommand InsertChildCommand { get; }
        public WorksCommand ParentCommand { get; }
        public TableStyleTools Styles { get; }
        public TableBorderTools Borders { get; }
        public TableSortTools Sorting { get; }
        public TableFormulaTools Formulas { get; }
        public TablePositionTools Positioning { get; }
        public string TablePath => _owner.TablePath();
        public Visibility ParentVisibility => UiState.Visible(_owner.ContainingCell is not null);
        public Visibility ChildrenVisibility => UiState.Visible(ChildTabs.Count != 0);
        public WorksCommand CopyCommand { get; }
        public WorksCommand BookmarkSelectionCommand { get; }
        public WorksCommand MergeCommand { get; }
        public WorksCommand SplitCommand { get; }
        public WorksCommand AddRowCommand { get; }
        public WorksCommand RemoveRowCommand { get; }
        public WorksCommand AddColumnCommand { get; }
        public WorksCommand RemoveColumnCommand { get; }
        public WorksCommand RemoveTableCommand { get; }
        public WorksCommand ApplyWidthCommand { get; }
        public WorksCommand FixedColumnsCommand { get; }
        public WorksCommand FitContentsCommand { get; }
        public WorksCommand FitColumnCommand { get; }
        public bool FixedColumns => _owner.Current?.Layout == TextTableLayout.Fixed;
        public bool FitContents => _owner.Current is { Layout: TextTableLayout.AutoFit, PreferredWidth: null or { Unit: TextTableWidthUnit.None } };
        public bool FitColumn => _owner.Current is { Layout: TextTableLayout.AutoFit, PreferredWidth: { Unit: TextTableWidthUnit.Percent, Value: 100 } };
        public bool WidthReadOnly => !_owner.CanSetFixedWidth;
        public WorksCommand LayoutCommand { get; }
        public WorksCommand ApplyHeaderRowsCommand { get; }
        public WorksCommand KeepRowsCommand { get; }
        public WorksCommand KeepRowsWithNextCommand { get; }
        public WorksCommand BreakBeforeRowsCommand { get; }
        public WorksCommand AlignTopCommand { get; }
        public WorksCommand AlignCenterCommand { get; }
        public WorksCommand AlignBottomCommand { get; }
        public WorksCommand ApplyMarginsCommand { get; }
        public bool LayoutOpen
        {
            get => _layoutOpen;
            private set
            {
                if (!Set(ref _layoutOpen, value)) return;
                if (value)
                {
                    Styles.Close();
                    Borders.Close();
                    Sorting.Close();
                    Formulas.Close();
                    Positioning.Close();
                }
                RefreshLayout();
                Notify(nameof(LayoutVisibility));
            }
        }
        public Visibility LayoutVisibility => UiState.Visible(LayoutOpen);
        private bool CanApply => _owner.CanEdit && _owner.Current is not null && _owner._grid is not null;
        public bool KeepTogether => _owner.RowsKeptTogether;
        public bool KeepRowsWithNext => _owner.RowParagraphRulesAreSet(rules => rules.KeepWithNext == true);
        public bool BreakBeforeRows => _owner.RowParagraphRulesAreSet(rules => rules.PageBreakBefore == true);
        public Visibility RowParagraphRulesVisibility => UiState.Visible(_owner.Current is { ParentCellId: null });
        public bool TopAligned => _alignment == TextTableVerticalAlignment.Top;
        public bool CenterAligned => _alignment == TextTableVerticalAlignment.Center;
        public bool BottomAligned => _alignment == TextTableVerticalAlignment.Bottom;

        public string HeaderRows
        {
            get => _headerRows;
            set { if (Set(ref _headerRows, value)) ApplyHeaderRowsCommand.Requery(); }
        }
        public string LeftMargin
        {
            get => _leftMargin;
            set { if (Set(ref _leftMargin, value)) ApplyMarginsCommand.Requery(); }
        }
        public string TopMargin
        {
            get => _topMargin;
            set { if (Set(ref _topMargin, value)) ApplyMarginsCommand.Requery(); }
        }
        public string RightMargin
        {
            get => _rightMargin;
            set { if (Set(ref _rightMargin, value)) ApplyMarginsCommand.Requery(); }
        }
        public string BottomMargin
        {
            get => _bottomMargin;
            set { if (Set(ref _bottomMargin, value)) ApplyMarginsCommand.Requery(); }
        }

        public string WidthPoints
        {
            get => _widthPoints;
            set { if (Set(ref _widthPoints, value)) ApplyWidthCommand.Requery(); }
        }
        public string Dimensions => _owner.Current is { } current && _owner._grid is { } grid
            ? $"{current.Rows.Length} 行 · {current.ColumnWidths.Length} 列 · {grid.Selection}" : "";
        public bool ReadOnly => !_owner.CanEdit;
        public Visibility GridVisibility => UiState.Visible(_owner.Current is not null);
        public Visibility EmptyVisibility => UiState.Visible(_owner.Current is null);
        internal void Refresh()
        {
            RefreshWidths();
            var children = _owner.SelectedCell is { } cell ? _owner._hierarchy!.TablesInCell(cell).Select(table => table.Id).ToArray() : [];
            if (!ChildTabs.Select(tab => tab.Id).SequenceEqual(children))
            {
                ChildTabs.Clear();
                for (int index = 0; index < children.Length; index++)
                {
                    var id = children[index];
                    ChildTabs.Add(new(id, $"子表格 {index + 1}", () => _owner.Select(id)));
                }
            }
            Notify(nameof(TablePath)); Notify(nameof(ParentVisibility)); Notify(nameof(ChildrenVisibility));
            InsertChildCommand.Requery(); ParentCommand.Requery();
            Notify(nameof(Dimensions)); Notify(nameof(GridVisibility)); Notify(nameof(EmptyVisibility)); Notify(nameof(ReadOnly));
            CopyCommand.Requery(); BookmarkSelectionCommand.Requery();
            MergeCommand.Requery(); SplitCommand.Requery(); AddRowCommand.Requery(); RemoveRowCommand.Requery();
            AddColumnCommand.Requery(); RemoveColumnCommand.Requery(); RemoveTableCommand.Requery();
            LayoutCommand.Requery();
            Styles.Refresh();
            Borders.Refresh();
            Sorting.Refresh();
            Formulas.Refresh();
            Positioning.Refresh();
            if (LayoutOpen) RefreshLayout();
        }

        private void CloseBordersAndLayout()
        {
            Borders.Close();
            Sorting.Close();
            Formulas.Close();
            Positioning.Close();
            LayoutOpen = false;
        }

        private void CloseStylesAndLayout()
        {
            Styles.Close();
            Sorting.Close();
            Formulas.Close();
            Positioning.Close();
            LayoutOpen = false;
        }

        private void OpenSorting()
        {
            Styles.Close();
            Borders.Close();
            Formulas.Close();
            Positioning.Close();
            LayoutOpen = false;
        }

        private void OpenFormulas()
        {
            Styles.Close();
            Borders.Close();
            Sorting.Close();
            Positioning.Close();
            LayoutOpen = false;
        }

        private void OpenPositioning()
        {
            Styles.Close();
            Borders.Close();
            Sorting.Close();
            Formulas.Close();
            LayoutOpen = false;
        }

        internal void RefreshWidths()
        {
            WidthPoints = _owner.Current is { } table && _owner._grid is { } grid && grid.Anchor.Column < table.ColumnWidths.Length
                ? (_owner._fittedWidths.IsDefault ? table.ColumnWidths : _owner._fittedWidths)[grid.Anchor.Column].ToString("0.##", CultureInfo.CurrentCulture) : "";
            Notify(nameof(FixedColumns)); Notify(nameof(FitContents)); Notify(nameof(FitColumn)); Notify(nameof(WidthReadOnly));
            ApplyWidthCommand.Requery(); FixedColumnsCommand.Requery(); FitContentsCommand.Requery(); FitColumnCommand.Requery();
        }

        internal bool TryHeaderRows(out int count) => int.TryParse(HeaderRows, CultureInfo.CurrentCulture, out count) &&
            count >= 0 && _owner.Current is { } table && count <= table.Rows.Length;

        internal bool TryMargins(out TextTableMargins? margins)
        {
            margins = null;
            if (!TryMargin(LeftMargin, out var left) || !TryMargin(TopMargin, out var top) ||
                !TryMargin(RightMargin, out var right) || !TryMargin(BottomMargin, out var bottom)) return false;
            margins = new(left, top, right, bottom);
            return true;

            static bool TryMargin(string value, out double? margin)
            {
                margin = null;
                if (string.IsNullOrWhiteSpace(value)) return true;
                if (!TryPoints(value, out double points)) return false;
                margin = points;
                return true;
            }
        }

        private void RefreshLayout()
        {
            var table = _owner.Current;
            HeaderRows = (table?.RepeatingHeaderRowCount ?? 0).ToString(CultureInfo.CurrentCulture);
            TextTableCell? cell = table is not null && _owner._grid is { } grid &&
                grid.Anchor.Row < table.Rows.Length && grid.Anchor.Column < table.ColumnWidths.Length
                ? new TextTableGrid(table).Resolve(grid.Anchor).Cell : null;
            LeftMargin = Format(cell?.Margins?.Left);
            TopMargin = Format(cell?.Margins?.Top);
            RightMargin = Format(cell?.Margins?.Right);
            BottomMargin = Format(cell?.Margins?.Bottom);
            _alignment = cell?.VerticalAlignment;
            Notify(nameof(KeepTogether)); Notify(nameof(TopAligned)); Notify(nameof(CenterAligned)); Notify(nameof(BottomAligned));
            Notify(nameof(KeepRowsWithNext)); Notify(nameof(BreakBeforeRows)); Notify(nameof(RowParagraphRulesVisibility));
            ApplyHeaderRowsCommand.Requery(); KeepRowsCommand.Requery(); AlignTopCommand.Requery();
            KeepRowsWithNextCommand.Requery(); BreakBeforeRowsCommand.Requery();
            AlignCenterCommand.Requery(); AlignBottomCommand.Requery(); ApplyMarginsCommand.Requery();

            static string Format(double? value) => value?.ToString("0.##", CultureInfo.CurrentCulture) ?? "";
        }
    }

    private sealed class TableTab(Guid id, string name, Action select) : Bindable
    {
        private bool _active;
        public Guid Id { get; } = id;
        public string Name { get; } = name;
        public WorksCommand SelectCommand { get; } = new(select);
        public bool IsCurrent { get => _active; set => Set(ref _active, value); }
    }
}
