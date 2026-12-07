using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class DataTableTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private WorksheetDataTable? _table;
        private Guid _sheet;
        private bool _open;
        private string _range = "", _row = "", _column = "", _status = "";

        internal DataTableTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane, () => owner.ActiveSheet is not null);
            UseSelection = new(UseGridSelection, () => owner._grid is not null);
            Apply = new(Save, CanEdit);
            Delete = new(Remove, () => _table is not null && CanEdit());
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Delete { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility ExistingVisibility => UiState.Visible(_table is not null);
        public string Range { get => _range; set => Set(ref _range, value); }
        public string RowInput { get => _row; set => Set(ref _row, value); }
        public string ColumnInput { get => _column; set => Set(ref _column, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Output => _table is { } table ? $"结果区域 {table.Output}  ·  {table.Output.Count:N0} 格" : "";

        internal void Close() => IsOpen = false;

        internal void Refresh()
        {
            Toggle.Requery();
            UseSelection.Requery();
            Apply.Requery();
            Delete.Requery();
        }

        internal void Sync(Worksheet sheet, CellAddress anchor, CellRange selection)
        {
            if (!IsOpen) return;
            var selected = sheet.DataTables.FirstOrDefault(table => table.Range.Contains(anchor));
            if (_sheet != sheet.Id || selected is not null && (_table is null || !_table.HasSameDefinition(selected)) ||
                _table is not null && !sheet.DataTables.Any(item => item.Id == _table.Id))
                Load(sheet, selected, selection);
        }

        private bool CanEdit() => _owner.CanEdit && _owner.ActiveSheet is { Protection: null, IsChartSheet: false };

        private void TogglePane()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (_owner.ActiveSheet is null || !_owner.TryCommitPendingInput()) return;
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close(); tools.Validation.Close(); tools.Conditions.Close(); tools.Filters.Close();
            tools.Tables.Close(); tools.Pivots.Close(); tools.Print.Close(); tools.Cleanup.Close(); tools.Charts.Close();
            tools.CloseAnnotations(); tools.Audit.Close(); tools.Outline.Close(); tools.GoalSeek.Close();
            tools.ArrayFormulas.Close(); tools.Sparklines.Close(); tools.ExternalLinks.Close(); tools.Calculation.Close(); tools.Scenarios.Close();
            IsOpen = true;
            UseGridSelection();
        }

        private void UseGridSelection()
        {
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            Load(sheet, sheet.DataTables.FirstOrDefault(table => table.Range.Contains(grid.Anchor)), grid.Selection);
        }

        private void Load(Worksheet sheet, WorksheetDataTable? table, CellRange selection)
        {
            _sheet = sheet.Id;
            _table = table;
            Range = (table?.Range ?? selection).ToString();
            RowInput = table?.RowInput?.ToString() ?? "";
            ColumnInput = table?.ColumnInput?.ToString() ?? "";
            Status = "";
            Notify(nameof(Output));
            Notify(nameof(ExistingVisibility));
            Refresh();
        }

        private void Save()
        {
            if (_owner.ActiveSheet is not { } sheet || !_owner.TryCommitPendingInput() || !_owner.RequireSingleWorksheet()) return;
            if (!WorksheetPrintSettings.TryParseArea(Range.Trim(), out var range) || range.Top == range.Bottom || range.Left == range.Right)
            {
                Status = "请选择包含标题行和标题列的矩形区域。";
                return;
            }
            if (!TryInput(RowInput, out var row) || !TryInput(ColumnInput, out var column) || row is null && column is null)
            {
                Status = "请输入至少一个工作表单元格地址，例如 B4。";
                return;
            }
            if (!_owner.Execute(new SetWorksheetDataTable(sheet.Id, _table?.Id ?? Guid.NewGuid(), range, row, column))) return;
            _owner._grid?.Select(range.Start, range.End, scroll: true);
            Status = $"已保存模拟运算表 {range}。";
        }

        private static bool TryInput(string value, out CellAddress? address)
        {
            address = null;
            if (string.IsNullOrWhiteSpace(value)) return true;
            if (!CellAddress.TryParse(value.Trim(), out var parsed)) return false;
            address = parsed;
            return true;
        }

        private void Remove()
        {
            if (_table is not { } table || !_owner.TryCommitPendingInput()) return;
            if (_owner.Execute(new DeleteWorksheetDataTable(_sheet, table.Id))) Status = "已删除模拟运算表。";
        }
    }
}
