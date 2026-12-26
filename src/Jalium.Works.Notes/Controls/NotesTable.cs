using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Notes;

internal interface INotesTableInput
{
    void Enter();
    void Paste(string text);
}

public sealed partial class NotesCard
{
    protected override void OnPreviewGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnPreviewGotKeyboardFocus(e);
        if (e.NewFocus is TextBox { DataContext: INotesTableInput cell }) cell.Enter();
        else if (e.NewFocus is TextBox { DataContext: INotesParagraphInput paragraph }) paragraph.Enter();
        else if (e.NewFocus is TextBox) (DataContext as INotesCardInput)?.Select();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || InputMethod.IsComposing) return;
        if (e.OriginalSource is TextBox { DataContext: INotesParagraphInput paragraph } field)
        {
            e.Handled = paragraph.HandleKey(field, e.Key, e.KeyboardModifiers);
            return;
        }
        if (e.Key != Key.V || e.KeyboardModifiers != ModifierKeys.Control ||
            e.OriginalSource is not TextBox { DataContext: INotesTableInput cell }) return;
        if (Clipboard.GetText() is not { } text || !text.Contains('\t') && !text.Contains('\n')) return;
        e.Handled = true;
        cell.Paste(text);
    }
}

public sealed partial class NotesWorkspace
{
    private sealed class TableCellState(CardState card, int row, int column, string value) : Bindable, INotesTableInput
    {
        private string _text = value;
        public string Name => $"表格第 {row + 1} 行第 {column + 1} 列";
        public bool Header => row == 0;
        public string Text
        {
            get => _text;
            set { if (Set(ref _text, value ?? "")) card.CellChanged(); }
        }

        internal void Sync(string text) => Set(ref _text, text, nameof(Text));
        public void Enter() => card.SelectCell(row, column);
        public void Paste(string text) => card.Paste(row, column, text);
    }

    private sealed partial class WorkspaceState
    {
        public CardState? SelectedTable => _currentCard is { Model.Content: NotesTable } table ? table : null;
        public Visibility SelectedTableVisibility => UiState.Visible(SelectedTable is not null);

        private void ToolbarChanged()
        {
            Notify(nameof(SelectedText)); Notify(nameof(SelectedTextVisibility));
            Notify(nameof(SelectedTable));
            Notify(nameof(SelectedTableVisibility));
        }
    }

    private sealed partial class CardState
    {
        private int _row, _column;
        private bool _tableChanged;
        public TableCellState[] Cells { get; private set; } = [];
        public int TableRows { get; private set; } = 1;
        public int TableColumns { get; private set; } = 1;
        public double TableHeight => TableRows * 31;
        public double TableWidth => Math.Max(ContentWidth - 32, TableColumns * 94);
        public Visibility TableVisibility => UiState.Visible(Model.Content is NotesTable);
        public WorksCommand ResizeTable { get; }

        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableCellState))]
        private void SetTable()
        {
            _tableChanged = false;
            if (Model.Content is not NotesTable table) return;
            int width = table.Rows[0].Length;
            if (TableRows == table.Rows.Length && TableColumns == width && Cells.Length != 0)
            {
                for (int i = 0; i < Cells.Length; i++) Cells[i].Sync(table.Rows[i / width][i % width]);
                return;
            }
            TableRows = table.Rows.Length;
            TableColumns = width;
            _row = Math.Min(_row, TableRows - 1);
            _column = Math.Min(_column, TableColumns - 1);
            Cells = [.. table.Rows.SelectMany((r, y) => r.Select((text, x) => new TableCellState(this, y, x, text)))];
            Notify(nameof(TableRows)); Notify(nameof(TableColumns)); Notify(nameof(Cells));
            Notify(nameof(TableWidth)); Notify(nameof(TableHeight));
        }

        internal void SelectCell(int row, int column)
        {
            _row = row;
            _column = column;
            _workspace.SetSelection(this);
        }

        internal void CellChanged()
        {
            _tableChanged = true;
            _workspace.DraftChanged();
        }

        private NotesEdit? EditCells(NotesTable table)
        {
            if (!_tableChanged) return null;
            var rows = table.Rows.ToBuilder();
            bool changed = false;
            for (int i = 0; i < Cells.Length; i++)
            {
                int r = i / TableColumns, c = i % TableColumns;
                if (rows[r][c] == Cells[i].Text) continue;
                rows[r] = rows[r].SetItem(c, Cells[i].Text);
                changed = true;
            }
            return changed ? new SetNotesObject(Model with { Content = new NotesTable(rows.ToImmutable()) }) : null;
        }

        internal void Paste(int row, int column, string text)
        {
            SelectCell(row, column);
            Apply(new PasteNotesTable(Model.Id, row, column, text), "已粘贴表格");
        }

        private void ChangeTable(string action)
        {
            if (Model.Content is not NotesTable || !IsSelected) return;
            bool row = action is "AddRow" or "DeleteRow";
            bool remove = action is "DeleteRow" or "DeleteColumn";
            int index = row ? _row : _column;
            Apply(new ChangeNotesTable(Model.Id, row ? NotesTableAxis.Row : NotesTableAxis.Column,
                remove ? index : index + 1, remove), (remove ? "已删除当前" : "已插入新") + (row ? "行" : "列"));
        }

        private void Apply(NotesEdit edit, string success)
        {
            if (_workspace.Session is not { } session) return;
            int count = session.Snapshot.History.Length;
            if (_workspace.CollectAndCommit([edit]))
                _workspace.Status = session.Snapshot.History.Length > count ? success + "，可从历史版本恢复" : success;
        }
    }
}
