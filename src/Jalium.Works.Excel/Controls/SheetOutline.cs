using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed record OutlineRow(WorksheetOutlineGroup Group, string Range, WorksCommand Jump, WorksCommand Toggle,
        WorksCommand Remove)
    {
        public string Level => $"第 {Group.Level} 层";
        public string ToggleCaption => Group.Collapsed ? "展开" : "折叠";
        public string ToggleName => ToggleCaption + " " + Range;
        public string JumpName => "定位 " + Range;
        public string RemoveName => "取消分组 " + Range;
        public Thickness Indent => new(10 * (Group.Level - 1), 0, 0, 0);
    }

    private sealed class OutlineTools : Bindable
    {
        private static readonly WorksheetSubtotalFunction[] Functions =
            [WorksheetSubtotalFunction.Sum, WorksheetSubtotalFunction.Average, WorksheetSubtotalFunction.CountNumbers,
                WorksheetSubtotalFunction.CountNonempty, WorksheetSubtotalFunction.Maximum, WorksheetSubtotalFunction.Minimum];
        private readonly ExcelEditor _owner;
        private WorksheetOutline? _drawnOutline;
        private Guid _sheetId;
        private bool _open, _byColumn, _subtotals, _hasHeader = true;
        private string _groupColumn = "", _totalColumns = "", _status = "";
        private int _function;
        private ImmutableArray<OutlineRow> _rows = [];

        internal OutlineTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane, () => owner.ActiveSheet is not null && owner._grid is not null);
            RowsMode = new(() => ByColumn = false);
            ColumnsMode = new(() => ByColumn = true);
            Group = new(GroupSelection, CanChange);
            ExpandAll = new(() => Change(outline => outline with
            {
                Groups = [.. outline.Groups.Select(group => group with { Collapsed = false })]
            }), () => CanChange() && Current.Groups.Any(group => group.Collapsed));
            CopyVisible = new(() =>
            {
                if (owner.CopySelection()) Status = "已复制可见单元格。";
            }, () => owner.ActiveSheet is not null && owner._grid is not null);
            PrepareSubtotals = new(() =>
            {
                _subtotals = !_subtotals;
                if (_subtotals && owner._grid?.Selection is { } range)
                {
                    GroupColumn = CellAddress.ColumnLabel(range.Left);
                    TotalColumns = range.Right > range.Left ? CellAddress.ColumnLabel(range.Right) : "";
                }
                Notify(nameof(SubtotalsVisibility));
            }, CanChange);
            Subtotal = new(InsertSubtotals, CanChange);
            Jump = new(value => { if (value is OutlineRow row) Navigate(row.Group); });
            Collapse = new(value =>
            {
                if (value is OutlineRow row)
                    Change(outline => outline.SetCollapsed(row.Group, !row.Group.Collapsed));
            }, value => value is OutlineRow row && CanChange() && (row.Group.Collapsed || Current.CanCollapse(row.Group)));
            Remove = new(value =>
            {
                if (value is OutlineRow row) Change(outline => outline.Ungroup(row.Group));
            }, value => value is OutlineRow && CanChange());
        }

        public WorksCommand Toggle { get; }
        public WorksCommand RowsMode { get; }
        public WorksCommand ColumnsMode { get; }
        public WorksCommand Group { get; }
        public WorksCommand ExpandAll { get; }
        public WorksCommand CopyVisible { get; }
        public WorksCommand PrepareSubtotals { get; }
        public WorksCommand Subtotal { get; }
        public WorksCommand Jump { get; }
        public WorksCommand Collapse { get; }
        public WorksCommand Remove { get; }
        public bool IsOpen => _open;
        public bool ByRow => !ByColumn;
        public bool ByColumn
        {
            get => _byColumn;
            private set
            {
                if (!Set(ref _byColumn, value)) return;
                Notify(nameof(ByRow));
                Notify(nameof(SummaryAfter));
                Notify(nameof(SummaryLabel));
                RefreshGroups();
            }
        }
        public bool SummaryAfter
        {
            get => ByColumn ? Current.SummaryRight : Current.SummaryBelow;
            set
            {
                if (value == SummaryAfter) return;
                if (CanChange())
                    Change(outline => ByColumn ? outline with { SummaryRight = value } : outline with { SummaryBelow = value });
                Notify(nameof(SummaryAfter));
            }
        }
        public string SummaryLabel => ByColumn ? "汇总列置于右侧" : "汇总行置于下方";
        public bool CanChangeOutline => CanChange();
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility SubtotalsVisibility => UiState.Visible(_subtotals);
        public string Selection => _owner._grid is { } grid ? $"选区 {grid.Selection}" : "";
        public string Summary => _rows.IsEmpty ? "当前轴暂无分组" : $"{_rows.Length} 个分组 · {_rows.Max(row => row.Group.Level)} 层";
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string GroupColumn { get => _groupColumn; set => Set(ref _groupColumn, value ?? ""); }
        public string TotalColumns { get => _totalColumns; set => Set(ref _totalColumns, value ?? ""); }
        public int Function { get => _function; set => Set(ref _function, value); }
        public bool HasHeader { get => _hasHeader; set => Set(ref _hasHeader, value); }
        public ImmutableArray<OutlineRow> Groups => _rows;

        private WorksheetOutline Current => _owner.ActiveSheet?.Outline ?? WorksheetOutline.Empty;
        private bool CanChange() => _owner.CanEdit && _owner.ActiveSheet is { Protection: null } && _owner._grid is not null;

        private void TogglePane()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close();
            tools.Validation.Close();
            tools.Conditions.Close();
            tools.Filters.Close();
            tools.Tables.Close();
            tools.Print.Close();
            tools.Protection.Close();
            tools.Cleanup.Close();
            tools.Charts.Close();
            tools.Sparklines.Close();
            tools.CloseAnnotations();
            tools.Audit.Close();
            SetOpen(true);
            Refresh();
        }

        internal void Close()
        {
            SetOpen(false);
            Status = "";
        }

        private void SetOpen(bool open)
        {
            if (Set(ref _open, open, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        internal void Refresh()
        {
            Toggle.Requery();
            if (!IsOpen) return;
            var sheet = _owner.ActiveSheet;
            if (sheet is null) { Close(); return; }
            if (_sheetId != sheet.Id || !ReferenceEquals(_drawnOutline, sheet.Outline))
            {
                if (_sheetId != sheet.Id) Status = "";
                _sheetId = sheet.Id;
                _drawnOutline = sheet.Outline;
                RefreshGroups();
                Notify(nameof(SummaryAfter));
            }
            Notify(nameof(Selection));
            Notify(nameof(CanChangeOutline));
            Group.Requery();
            ExpandAll.Requery();
            CopyVisible.Requery();
            PrepareSubtotals.Requery();
            Subtotal.Requery();
            Collapse.Requery();
            Remove.Requery();
        }

        private void RefreshGroups()
        {
            var axis = ByColumn ? WorksheetAxis.Column : WorksheetAxis.Row;
            _rows = [.. Current.Groups.Where(group => group.Axis == axis).OrderBy(group => group.First).ThenBy(group => group.Level)
                .Select(group => new OutlineRow(group, RangeName(group), Jump, Collapse, Remove))];
            Notify(nameof(Groups));
            Notify(nameof(Summary));
        }

        private static string RangeName(WorksheetOutlineGroup group)
        {
            string first = group.Axis == WorksheetAxis.Row ? (group.First + 1).ToString() : CellAddress.ColumnLabel(group.First);
            string last = group.Axis == WorksheetAxis.Row ? (group.Last + 1).ToString() : CellAddress.ColumnLabel(group.Last);
            return $"{(group.Axis == WorksheetAxis.Row ? "行" : "列")} {first}–{last}";
        }

        private void GroupSelection()
        {
            if (_owner._grid is not { } grid) return;
            var range = grid.Selection;
            Change(outline => ByColumn ? outline.Group(WorksheetAxis.Column, range.Left, range.Right) :
                outline.Group(WorksheetAxis.Row, range.Top, range.Bottom));
        }

        private void Change(Func<WorksheetOutline, WorksheetOutline> edit)
        {
            if (!CanChange() || _owner.ActiveSheet is not { } sheet) return;
            _owner.CommitPendingInput();
            try
            {
                if (_owner.Execute(new SetWorksheetOutline(sheet.Id, edit(Current)))) Status = "已更新工作表大纲。";
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException)
            {
                Status = error.Message;
            }
            Refresh();
        }

        private void Navigate(WorksheetOutlineGroup group)
        {
            if (_owner._grid is not { } grid) return;
            int position = group.Collapsed ? Current.SummaryPosition(group) : group.First;
            var address = group.Axis == WorksheetAxis.Row ? new CellAddress(position, grid.Anchor.Column) :
                new CellAddress(grid.Anchor.Row, position);
            grid.Select(address, address, scroll: true);
            _owner.Activate();
        }

        private void InsertSubtotals()
        {
            if (!CanChange() || _owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            if (!Column(GroupColumn, out int group) || Function < 0 || Function >= Functions.Length)
            {
                Status = "输入分组列字母，例如 A。";
                return;
            }
            var columns = ImmutableArray.CreateBuilder<int>();
            foreach (string value in TotalColumns.Split([',', '，', '、'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Column(value, out int column))
                {
                    Status = "输入汇总列字母，多个列用逗号分隔。";
                    return;
                }
                columns.Add(column);
            }
            _owner.CommitPendingInput();
            if (_owner.Execute(new InsertWorksheetSubtotals(sheet.Id, grid.Selection, group, columns.ToImmutable(), Functions[Function], HasHeader)))
            {
                ByColumn = false;
                Status = "已插入可追踪的小计公式及行分组。";
            }
            Refresh();

            static bool Column(string value, out int index)
            {
                index = -1;
                value = value.Trim();
                if (value.Length is < 1 or > 3 || !value.All(char.IsAsciiLetter) || !CellAddress.TryParse(value + "1", out var address))
                    return false;
                index = address.Column;
                return true;
            }
        }
    }
}
