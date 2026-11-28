using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordTables
{
    private sealed class TableSortTools : Bindable
    {
        private readonly WordTables _owner;
        private readonly Action _closeOtherTools;
        private TextTable? _table;
        private bool _open, _preserveHeader = true, _matchCase;
        private int _scope;
        private string _locale = "";
        private string[] _columns = [];

        internal TableSortTools(WordTables owner, Action closeOtherTools)
        {
            _owner = owner;
            _closeOtherTools = closeOtherTools;
            ToggleCommand = new(Toggle, () => owner.Current is not null);
            HeadersCommand = new(ToggleHeaders, () => CanConfigure);
            CaseCommand = new(() => { Set(ref _matchCase, !_matchCase, nameof(MatchCase)); }, () => CanConfigure);
            AddKeyCommand = new(AddKey, () => CanConfigure && Keys.Count < WordTableSorting.MaximumKeys);
            ApplyCommand = new(Apply, CanSort);
        }

        public WorksCommand ToggleCommand { get; }
        public WorksCommand HeadersCommand { get; }
        public WorksCommand CaseCommand { get; }
        public WorksCommand AddKeyCommand { get; }
        public WorksCommand ApplyCommand { get; }
        public ObservableCollection<TableSortKeyEditor> Keys { get; } = [];
        public string[] Scopes { get; } = ["整张表", "所选行"];
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool PreserveHeader => _preserveHeader;
        public bool MatchCase => _matchCase;
        public bool CanConfigure => _owner.CanEdit && _owner.Current is not null;
        public int Scope
        {
            get => _scope;
            set { if (Set(ref _scope, value)) ApplyCommand.Requery(); }
        }
        public string Locale
        {
            get => _locale;
            set { if (Set(ref _locale, value ?? "")) ApplyCommand.Requery(); }
        }

        internal void Close() => SetOpen(false);

        internal void Refresh()
        {
            ToggleCommand.Requery();
            if (!IsOpen) return;
            if (_owner.Current is not { } table)
            {
                Close();
                return;
            }
            if (!ReferenceEquals(_table, table))
            {
                if (_table?.Id != table.Id)
                {
                    Keys.Clear();
                    Scope = 0;
                    Set(ref _preserveHeader, true, nameof(PreserveHeader));
                }
                _table = table;
                RefreshColumns(table);
            }
            if (Keys.Count == 0) AddKey();
            Notify(nameof(CanConfigure));
            Requery();
        }

        private void Toggle()
        {
            if (!IsOpen) _closeOtherTools();
            SetOpen(!IsOpen);
        }

        private void SetOpen(bool open)
        {
            if (!Set(ref _open, open, nameof(IsOpen))) return;
            if (open) Refresh();
            Notify(nameof(Visibility));
        }

        private void ToggleHeaders()
        {
            Set(ref _preserveHeader, !_preserveHeader, nameof(PreserveHeader));
            if (_table is { } table) RefreshColumns(table);
            ApplyCommand.Requery();
        }

        private void RefreshColumns(TextTable table)
        {
            var labels = new string[table.ColumnWidths.Length];
            var grid = new TextTableGrid(table);
            for (int index = 0; index < labels.Length; index++)
            {
                string column = CellAddress.ColumnLabel(index);
                string header = PreserveHeader ? grid.Resolve(new(0, index)).Cell.Paragraphs[0].Text.Trim() : "";
                if (header.Length > 28)
                    header = string.Concat(header.AsSpan(0, char.IsHighSurrogate(header[27]) ? 27 : 28).TrimEnd(), "…");
                labels[index] = header.Length == 0 ? $"列 {column}" : $"{column} · {header}";
            }
            if (_columns.SequenceEqual(labels)) return;
            _columns = labels;
            foreach (var row in Keys) row.UpdateColumns(labels);
        }

        private void AddKey()
        {
            if (_columns.Length == 0) return;
            int column = _owner._grid?.Anchor.Column ?? 0;
            if (Keys.Count != 0)
                column = Enumerable.Range(0, _columns.Length).FirstOrDefault(candidate => Keys.All(row => row.Column != candidate), column);
            Keys.Add(new(this, _columns, Math.Clamp(column, 0, _columns.Length - 1)));
            Requery();
        }

        internal void RemoveKey(TableSortKeyEditor key)
        {
            if (Keys.Count <= 1) return;
            Keys.Remove(key);
            Requery();
        }

        internal void RefreshOptions() => ApplyCommand.Requery();

        private void Requery()
        {
            HeadersCommand.Requery(); CaseCommand.Requery(); AddKeyCommand.Requery(); ApplyCommand.Requery();
            foreach (var key in Keys) key.RemoveCommand.Requery();
        }

        private bool TryLocale(out string? name)
        {
            name = Locale.Trim();
            if (name.Length == 0) { name = null; return true; }
            try { name = CultureInfo.GetCultureInfo(name).Name; return true; }
            catch (CultureNotFoundException) { return false; }
        }

        private int HeaderRows(TextTable table) => PreserveHeader ? Math.Max(1, table.RepeatingHeaderRowCount) : 0;

        private bool CanSort() =>
            CanConfigure && (uint)Scope <= 1 && _owner.Current is { } table && _owner._grid is { } grid &&
            (Scope == 0 ? table.Rows.Length - HeaderRows(table) >= 2 :
                grid.Selection.Bottom - Math.Max(grid.Selection.Top, HeaderRows(table)) >= 1) &&
            TryLocale(out _) && Keys.Count > 0 && Keys.All(key =>
                (uint)key.Column < (uint)table.ColumnWidths.Length && (uint)key.Type <= 2 && (uint)key.Direction <= 1);

        private void Apply()
        {
            if (!CanSort() || _owner._grid is not { } grid || !TryLocale(out string? locale)) return;
            _owner.Commit();
            bool changed = _owner.Apply(table => WordTableSorting.Sort(table,
                new([.. Keys.Select(key => new WordTableSortKey(key.Column, (WordTableSortType)key.Type, (SortDirection)key.Direction))],
                    HeaderRows(table), Scope == 1 ? grid.Selection.Top : null, Scope == 1 ? grid.Selection.Bottom : null, locale, MatchCase)));
            if (changed) _owner._editor?.Report?.Invoke("表格行已排序。");
        }
    }

    private sealed class TableSortKeyEditor : Bindable
    {
        private readonly TableSortTools _tools;
        private string[] _columns;
        private int _column, _type, _direction;

        internal TableSortKeyEditor(TableSortTools tools, string[] columns, int column)
        {
            _tools = tools;
            _columns = columns;
            _column = column;
            RemoveCommand = new(() => tools.RemoveKey(this), () => tools.CanConfigure && tools.Keys.Count > 1);
        }

        public string[] Columns => _columns;
        public string[] Types { get; } = ["文本", "数值", "日期"];
        public string[] Directions { get; } = ["升序", "降序"];
        public WorksCommand RemoveCommand { get; }
        public int Column { get => _column; set { if (Set(ref _column, value)) _tools.RefreshOptions(); } }
        public int Type { get => _type; set { if (Set(ref _type, value)) _tools.RefreshOptions(); } }
        public int Direction { get => _direction; set { if (Set(ref _direction, value)) _tools.RefreshOptions(); } }

        internal void UpdateColumns(string[] labels)
        {
            int selected = Math.Clamp(_column, 0, labels.Length - 1);
            _columns = labels;
            Notify(nameof(Columns));
            Column = selected;
        }
    }
}
