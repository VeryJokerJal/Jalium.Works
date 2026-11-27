using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed class WordTables : Control
{
    private readonly TableModel _model;
    private WordEditor? _editor;
    private TextDocument? _document;
    private CellGrid? _grid;
    private Guid _selected;

    static WordTables() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordTables), new FrameworkPropertyMetadata(typeof(WordTables)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableTab))]
    public WordTables()
    {
        _model = new TableModel(this);
        DataContext = _model;
    }

    public override void OnApplyTemplate()
    {
        if (_grid is not null)
        {
            _grid.CellEdited -= CellEdited;
            _grid.ClearRequested -= ClearCell;
            _grid.CopyRequested -= CopyTableRequested;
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
            _grid.Zoom = .87;
            RefreshGrid(reset: true);
        }
    }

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
        _editor = editor;
        _document = document;
        if (Current is null)
            _selected = document.Tables.IsEmpty ? Guid.Empty : document.Tables[0].Id;
        if (!_model.Tabs.Select(tab => tab.Id).SequenceEqual(document.Tables.Select(table => table.Id)))
        {
            _model.Tabs.Clear();
            for (int i = 0; i < document.Tables.Length; i++)
            {
                var id = document.Tables[i].Id;
                _model.Tabs.Add(new TableTab(id, $"表格 {i + 1}", () => Select(id)));
            }
        }
        if (!ReferenceEquals(old, Current))
            RefreshGrid(reset: old?.Id != _selected);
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

    private void RefreshGrid(bool reset)
    {
        if (_grid is null)
            return;
        if (Current is not { } table)
        {
            _grid.SetSheet(null, null, true, 1, 1);
            return;
        }
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < table.Rows.Length; row++)
        {
            var target = table.Rows[row];
            int column = 0;
            foreach (var cell in target.Cells)
            {
                string input = CellText(cell);
                for (int span = 0; span < cell.ColumnSpan; span++)
                    cells[new CellAddress(row, column + span)] = new Cell(span == 0 ? input : "", CellValueKind.Text,
                        new CellStyle(Bold: target.Header, Fill: cell.Fill ?? (target.Header ? "#E5EDE4" : null)));
                column += cell.ColumnSpan;
            }
        }
        var sheet = new Worksheet(table.Id, "Table", cells.ToImmutable());
        _grid.SetSheet(sheet, new WorkbookCalculation(new WorkbookDocument(table.Id, [sheet])), !CanEdit, table.Rows.Length, table.ColumnWidths.Length);
        if (reset)
            _grid.Restore(default);
    }

    private void UpdateToolbar()
    {
        foreach (var tab in _model.Tabs) tab.IsCurrent = tab.Id == _selected;
        _model.Refresh();
    }

    private void AddRow()
    {
        Commit();
        if (Current is { } table)
        {
            int index = Math.Min(table.Rows.Length, (_grid?.Anchor.Row ?? table.Rows.Length - 1) + 1);
            Change(table with { Rows = table.Rows.Insert(index, TextTableRow.Create(table.ColumnWidths.Length)) });
            _grid?.Select(new CellAddress(index, 0), new CellAddress(index, 0), scroll: true);
        }
    }

    private void RemoveRow()
    {
        Commit();
        if (Current is { Rows.Length: > 1 } table && _grid is not null)
            Change(table with { Rows = table.Rows.RemoveAt(_grid.Anchor.Row) });
    }

    private void RemoveTable()
    {
        Commit();
        if (CanEdit && Current is { } table)
            _editor!.ChangeTables(_document!.Tables.Remove(table));
    }

    private void Change(TextTable replacement)
    {
        if (CanEdit && Current is { } table)
            _editor!.ChangeTables(_document!.Tables.Replace(table, replacement));
    }

    private void CellEdited(object? sender, GridCellEdit e) => Edit(e.Address, e.Text);
    private void ClearCell(object? sender, EventArgs e)
    {
        if (_grid is not null && _grid.Selection.Count == 1)
            Edit(_grid.Anchor, "");
    }

    private void Edit(CellAddress address, string value)
    {
        if (!CanEdit || Current is not { } table || address.Row >= table.Rows.Length)
            return;
        var row = table.Rows[address.Row];
        int first = 0;
        foreach (var cell in row.Cells)
        {
            if (address.Column < first + cell.ColumnSpan)
            {
                if (value == CellText(cell))
                    return;
                var lines = value.ReplaceLineEndings("\n").Split('\n');
                var items = lines.Select((line, index) =>
                {
                    if (index >= cell.Paragraphs.Length)
                        return TextParagraph.Create(line);
                    var old = cell.Paragraphs[index];
                    return old.Text == line ? old : TextNavigation.ReplaceRuns(old,
                        [new TextRun(line, old.Runs.FirstOrDefault()?.Format ?? new TextFormat())]);
                }).ToImmutableArray();
                var replacement = row with { Cells = row.Cells.Replace(cell, cell with { Paragraphs = items }) };
                Change(table with { Rows = table.Rows.Replace(row, replacement) });
                return;
            }
            first += cell.ColumnSpan;
        }
    }

    private static string CellText(TextTableCell cell) => string.Join('\n', cell.Paragraphs.Select(paragraph => paragraph.Text));

    private sealed class TableModel : Bindable
    {
        private readonly WordTables _owner;

        internal TableModel(WordTables owner)
        {
            _owner = owner;
            CopyCommand = new(owner.CopyTable, () => owner.Current is not null);
            AddCommand = new(owner.AddRow, () => owner.CanEdit && owner.Current is not null);
            RemoveRowCommand = new(owner.RemoveRow, () => owner.CanEdit && owner.Current?.Rows.Length > 1);
            RemoveTableCommand = new(owner.RemoveTable, () => owner.CanEdit && owner.Current is not null);
        }
        public ObservableCollection<TableTab> Tabs { get; } = [];
        public WorksCommand CopyCommand { get; }
        public WorksCommand AddCommand { get; }
        public WorksCommand RemoveRowCommand { get; }
        public WorksCommand RemoveTableCommand { get; }
        public string Dimensions => _owner.Current is { } current ? $"{current.Rows.Length} 行 · {current.ColumnWidths.Length} 列" : "";
        public Visibility GridVisibility => UiState.Visible(_owner.Current is not null);
        public Visibility EmptyVisibility => UiState.Visible(_owner.Current is null);
        internal void Refresh()
        {
            Notify(nameof(Dimensions)); Notify(nameof(GridVisibility)); Notify(nameof(EmptyVisibility));
            CopyCommand.Requery(); AddCommand.Requery(); RemoveRowCommand.Requery(); RemoveTableCommand.Requery();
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
