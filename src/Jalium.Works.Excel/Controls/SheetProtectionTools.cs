using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class ProtectionTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private CancellationTokenSource? _operation;
        private bool _open, _allowFormatting, _allowSort, _allowFilter;
        private string _status = "";

        internal ProtectionTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (IsOpen) { Close(); owner.Activate(); return; }
                owner.CommitPendingInput();
                owner._tools.SortOpen = false;
                owner._tools.Management.Close();
                owner._tools.Names.Close();
                owner._tools.Validation.Close();
                owner._tools.Filters.Close();
                owner._tools.Conditions.Close();
                owner._tools.Tables.Close();
                owner._tools.Print.Close();
                owner._tools.Cleanup.Close();
                owner._tools.Charts.Close();
                owner._tools.Sparklines.Close();
                owner._tools.CloseAnnotations();
                owner._tools.Audit.Close();
                owner._tools.Outline.Close();
                Set(ref _open, true, nameof(IsOpen));
                Notify(nameof(Visibility));
                Status = "";
                Refresh();
            }, () => owner.ActiveSheet is not null);
            ChangeProtection = new(value => _ = ChangeAsync(value is "Workbook"), _ => owner.CanEdit && _operation is null);
            CellLock = new(value => ChangeCellLock(value is "Lock"), _ => CanSetCellLock);
            AddEditableRange = new(AddRange, () => owner.CanEdit && owner.ActiveSheet is { Protection: null } && owner._grid is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand ChangeProtection { get; }
        public WorksCommand CellLock { get; }
        public WorksCommand AddEditableRange { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility PermissionsVisibility => UiState.Visible(IsOpen && _owner.ActiveSheet is { Protection: null });
        public string WorkbookAction => _owner._workbook?.Protection is null ? "保护工作簿结构" : "取消工作簿保护";
        public string WorksheetAction => _owner.ActiveSheet?.Protection is null ? "保护工作表" : "取消工作表保护";
        public string ActiveSheetName => _owner.ActiveSheet?.Name ?? "";
        public string Selection => _owner._grid?.Selection.ToString() ?? "";
        public string EditableAreas => _owner.ActiveSheet is { EditableRanges.IsEmpty: false } sheet
            ? string.Join("、", sheet.EditableRanges.Take(10).SelectMany(range => range.Areas.Take(3))) : "";
        public Visibility EditableAreaVisibility => UiState.Visible(EditableAreas.Length != 0);
        public bool AllowFormatting { get => _allowFormatting; set => Set(ref _allowFormatting, value); }
        public bool AllowSort { get => _allowSort; set => Set(ref _allowSort, value); }
        public bool AllowFilter { get => _allowFilter; set => Set(ref _allowFilter, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }

        private bool CanSetCellLock => _owner.CanEdit && _owner.ActiveSheet is { Protection: null } &&
            _owner._grid?.Selection.Count <= 20_000;

        internal void Refresh()
        {
            Toggle.Requery();
            if (!IsOpen) return;
            Notify(nameof(ActiveSheetName)); Notify(nameof(Selection)); Notify(nameof(WorkbookAction)); Notify(nameof(WorksheetAction));
            Notify(nameof(PermissionsVisibility)); Notify(nameof(EditableAreas)); Notify(nameof(EditableAreaVisibility));
            ChangeProtection.Requery(); CellLock.Requery(); AddEditableRange.Requery();
        }

        internal void Close()
        {
            if (_owner._protectionPassword is { } password) password.Password = "";
            _operation?.Cancel();
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        private async Task ChangeAsync(bool isWorkbook)
        {
            if (!_owner.RequireSingleWorksheet()) return;
            if (_operation is not null || _owner.Session is not { IsReadOnly: false } session) return;
            _owner.CommitPendingInput();
            if (_owner.ActiveSheet is not { } sheet || _owner._workbook is not { } book) return;
            string password = _owner._protectionPassword?.Password ?? "";
            if (_owner._protectionPassword is { } input) input.Password = "";
            if (password.Length > 255)
            {
                Status = "密码最多包含 255 个字符。";
                return;
            }
            bool removing = isWorkbook ? book.Protection is not null : sheet.Protection is not null;
            Guid? sheetId = isWorkbook ? null : sheet.Id;
            var snapshot = session.Snapshot;
            using var action = _operation = new CancellationTokenSource();
            var token = action.Token;
            Status = "正在处理保护设置…";
            Refresh();
            try
            {
                if (removing)
                {
                    await Task.Run(() => session.RemoveSpreadsheetProtection(sheetId, password.AsSpan(), token, snapshot.Revision), token);
                }
                else
                {
                    var key = password.Length == 0 ? null : await Task.Run(() => SpreadsheetProtectionKey.Create(password.AsSpan(), token), token);
                    token.ThrowIfCancellationRequested();
                    DocumentEdit edit = isWorkbook ? new SetWorkbookProtection(new(key)) :
                        new SetWorksheetProtection(sheet.Id, new(key, AllowFormatting, AllowSort, AllowFilter));
                    session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
                }
                if (!token.IsCancellationRequested) Status = removing ? "已取消保护。" : "保护已启用。";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (InvalidOperationException error)
            {
                if (!token.IsCancellationRequested) Status = error.Message;
            }
            finally
            {
                _operation = null;
                Refresh();
            }
        }

        private void ChangeCellLock(bool locked)
        {
            if (!CanSetCellLock || _owner._grid is not { } grid || _owner.ActiveSheet is not { } sheet) return;
            var selection = grid.Selection;
            var edits = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
            for (int row = selection.Top; row <= selection.Bottom; row++)
                for (int column = selection.Left; column <= selection.Right; column++)
                {
                    var address = new CellAddress(row, column);
                    var previous = sheet.Cells.GetValueOrDefault(address);
                    if ((previous?.Style?.Locked != false) == locked) continue;
                    var next = (previous?.Style ?? new CellStyle()) with { Locked = locked ? null : false };
                    edits[address] = (previous ?? new Cell("")) with { Style = next == new CellStyle() ? null : next };
                }
            if (edits.Count > 0 && !_owner.Execute(new SetCells(sheet.Id, edits.ToImmutable()))) return;
            Status = locked ? "已锁定选区。" : "已将选区设为未锁定。";
        }

        private void AddRange()
        {
            if (_owner.ActiveSheet is not { Protection: null } sheet || _owner._grid is not { } grid) return;
            var area = grid.Selection;
            if (sheet.EditableRanges.Any(rule => rule.Key is null && rule.SecurityDescriptor is null &&
                rule.Areas.Length == 1 && rule.Areas[0] == area))
            {
                Status = "选区已在可编辑区域中。";
                return;
            }
            string title = $"可编辑 {area}";
            for (int index = 2; sheet.EditableRanges.Any(rule => string.Equals(rule.Name, title, StringComparison.OrdinalIgnoreCase)); index++)
                title = $"可编辑 {area} ({index})";
            if (_owner.Execute(new SetWorksheetEditableRanges(sheet.Id, sheet.EditableRanges.Add(new(title, [area])))))
                Status = "已允许编辑选区。";
        }
    }
}
