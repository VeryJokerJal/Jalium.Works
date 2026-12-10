using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class ArrayFormulaTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private WorksheetArrayFormula? _array;
        private Guid _sheetId;
        private bool _open;
        private string _range = "", _formula = "", _status = "";

        internal ArrayFormulaTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane, () => owner.ActiveSheet is not null);
            UseSelection = new(LoadSelection, () => owner._grid is not null);
            SelectWhole = new(SelectArray, () => owner._grid is not null && _array is not null);
            Apply = new(Save, CanEdit);
            Delete = new(Remove, () => CanEdit() && _array is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand SelectWhole { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Delete { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility ExistingVisibility => UiState.Visible(_array is not null);
        public string Range { get => _range; set => Set(ref _range, value); }
        public string Formula { get => _formula; set => Set(ref _formula, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }

        internal void RefreshFormulaPresentation(WorksheetFormulaLocale previousLocale, WorkbookReferenceStyle previousStyle)
        {
            if (!IsOpen) return;
            bool knownRange = TryRange(previousStyle, out var range);
            var origin = knownRange ? range.Start : _array?.Anchor ?? _owner._grid?.Anchor ?? default;
            Formula = _owner.ChangeFormulaPresentation(Formula, previousLocale, previousStyle, origin, _sheetId);
            if (knownRange) Range = _owner.DisplayRangeAddress(range);
            Notify(nameof(ArrayCaption));
        }

        public string ArrayCaption => _array is { } array ? $"{_owner.DisplayRangeAddress(array.Range)} · {array.Range.Count:N0} 个固定单元格" : "";
        public bool CanSetLegacyMode => _owner.CanEdit;

        public bool LegacyMode
        {
            get => _owner._workbook?.LegacyImplicitIntersection == true;
            set
            {
                if (value == LegacyMode || !_owner.CanEdit) return;
                _owner.CommitPendingInput();
                if (_owner.Execute(new SetWorkbookLegacyIntersection(value)))
                    Status = value ? "已启用旧版隐式交集。" : "已关闭旧版隐式交集。";
                Notify(nameof(LegacyMode));
            }
        }

        internal void Close() => IsOpen = false;

        internal void Refresh()
        {
            Notify(nameof(LegacyMode));
            Notify(nameof(CanSetLegacyMode));
            Requery();
        }

        internal void Sync(Worksheet sheet, CellAddress anchor, CellRange selection)
        {
            if (!IsOpen) return;
            var current = sheet.ArrayFormulaAt(anchor);
            if (_sheetId != sheet.Id || current is not null && !ReferenceEquals(_array, current) ||
                _array is not null && !sheet.ArrayFormulas.Any(candidate => candidate.Id == _array.Id))
                Load(sheet, current, selection);
        }

        internal void ApplyFromFormulaBar(string input)
        {
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid || !CanEdit()) return;
            var existing = sheet.ArrayFormulaAt(grid.Anchor);
            if (existing is not null && grid.Selection != existing.Range)
            {
                _owner.Report?.Invoke("请选中整个固定数组区域后再重新输入公式。");
                return;
            }
            Save(sheet, existing?.Id ?? Guid.NewGuid(), grid.Selection, input);
        }

        private void TogglePane()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            _owner.CommitPendingInput();
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close(); tools.Validation.Close(); tools.Conditions.Close(); tools.Filters.Close();
            tools.Tables.Close(); tools.Pivots.Close(); tools.Print.Close(); tools.Cleanup.Close(); tools.Charts.Close();
            tools.CloseAnnotations(); tools.Audit.Close(); tools.Outline.Close(); tools.GoalSeek.Close();
            tools.Sparklines.Close();
            IsOpen = true;
            Load(sheet, sheet.ArrayFormulaAt(grid.Anchor), grid.Selection);
        }

        private void LoadSelection()
        {
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            Load(sheet, sheet.ArrayFormulaAt(grid.Anchor), grid.Selection);
        }

        private void Load(Worksheet sheet, WorksheetArrayFormula? array, CellRange selection)
        {
            _sheetId = sheet.Id;
            _array = array;
            Range = _owner.DisplayRangeAddress(array?.Range ?? selection);
            Formula = array is not null && WorksheetProtectionPolicy.CanShowFormula(sheet, array.Anchor)
                ? _owner.PresentFormula(sheet.Cells.GetValueOrDefault(array.Anchor)?.Input ?? "", array.Anchor) : "";
            Status = "";
            Notify(nameof(ArrayCaption));
            Notify(nameof(ExistingVisibility));
            Requery();
        }

        private void Save()
        {
            if (_owner.ActiveSheet is not { } sheet) return;
            if (!TryRange(_owner.ReferenceStyle, out var range))
            {
                Status = _owner.ReferenceStyle == WorkbookReferenceStyle.R1C1
                    ? "请输入固定区域，例如 R1C4:R4C4。" : "请输入固定区域，例如 D1:D4。";
                return;
            }
            Save(sheet, _array?.Id ?? Guid.NewGuid(), range, Formula);
        }

        private bool TryRange(WorkbookReferenceStyle style, out CellRange range)
        {
            range = default;
            string address = Range;
            if (style == WorkbookReferenceStyle.R1C1)
            {
                if (!WorkbookReferences.TryFromR1C1("=" + address, _owner._grid?.Anchor ?? default, out var canonical)) return false;
                address = canonical[1..];
            }
            var parts = address.Split(':', 2);
            if (!CellAddress.TryParse(parts[0], out var start)) return false;
            var end = start;
            if (parts.Length > 1 && !CellAddress.TryParse(parts[1], out end)) return false;
            var bounds = new CellRange(start, end);
            range = new(new(bounds.Top, bounds.Left), new(bounds.Bottom, bounds.Right));
            return true;
        }

        private void Save(Worksheet sheet, Guid id, CellRange range, string expression)
        {
            expression = expression.Trim();
            if (!expression.StartsWith('='))
            {
                Status = "请输入以 = 开头的公式。";
                if (!IsOpen) _owner.Report?.Invoke(Status);
                return;
            }
            var anchor = new CellAddress(range.Top, range.Left);
            if (!_owner.CanonicalFormula(expression, anchor, out expression))
            {
                Status = "请输入符合当前语言和引用样式的公式。";
                if (!IsOpen) _owner.Report?.Invoke(Status);
                return;
            }
            if (!_owner.Execute(new SetWorksheetArrayFormula(sheet.Id, id, range, expression))) return;
            _owner._grid?.Select(range.Start, range.End, scroll: true);
            Status = $"已保存固定数组 {_owner.DisplayRangeAddress(range)}。";
        }

        private void Remove()
        {
            if (_array is not { } array || _owner.ActiveSheet is not { } sheet) return;
            if (!_owner.Execute(new DeleteWorksheetArrayFormula(sheet.Id, array.Id))) return;
            Status = $"已删除整个固定数组 {_owner.DisplayRangeAddress(array.Range)}。";
        }

        private void SelectArray()
        {
            if (_array is { } array) _owner._grid?.Select(array.Range.Start, array.Range.End, scroll: true);
        }

        private bool CanEdit() => _owner.CanEdit && _owner.ActiveSheet is { Protection: null };

        private void Requery()
        {
            Toggle.Requery(); UseSelection.Requery(); SelectWhole.Requery(); Apply.Requery(); Delete.Requery();
        }
    }
}
