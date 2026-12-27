using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private (Guid Sheet, WorksheetSelection Selection, WorkbookCalculation Calculation)? _selectionSummaryRequest;
    private CancellationTokenSource? _selectionSummaryCancellation;

    private void ReportSelectionError(string message) => Report?.Invoke(message);

    private bool RequireSingleArea()
    {
        if (_grid?.HasMultipleAreas != true) return true;
        const string message = "此操作需要一个连续选区。";
        SetStatus(message);
        ReportSelectionError(message);
        return false;
    }

    private bool HandleNavigationShortcut(KeyEventArgs input)
    {
        if (input.Handled || ActiveSheet is null) return false;
        if (input.Key == Key.F8 && input.KeyboardModifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (!_tools.Embedded.Toggle.CanExecute(null)) return false;
            _tools.Embedded.Toggle.Execute(null);
        }
        else if (input.Key == Key.Escape && _tools.Embedded.IsOpen)
            _tools.Embedded.Close(true);
        else if (input.Key == Key.F11 && input.KeyboardModifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            _tools.Charts.ToggleAdvanced();
        else if (input.Key == Key.Escape && _tools.Charts.AdvancedOpen)
            _tools.Charts.ToggleAdvanced();
        else if (input.Key == Key.F5 && input.KeyboardModifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (!_tools.DataCards.Toggle.CanExecute(null)) return false;
            _tools.DataCards.Toggle.Execute(null);
        }
        else if (input.Key == Key.Escape && _tools.DataCards.IsOpen)
            _dataCard?.Dismiss();
        else if (input.Key == Key.F5 || input.Key == Key.G && (input.KeyboardModifiers & ModifierKeys.Control) != 0)
        {
            _tools.Navigation.Open();
            _addressBox?.Focus();
            _addressBox?.SelectAll();
        }
        else if (input.Key == Key.F7 && input.KeyboardModifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (!_tools.Filters.Toggle.CanExecute(null)) return false;
            _tools.Filters.Toggle.Execute(null);
        }
        else if (input.Key == Key.Escape && _tools.Filters.IsOpen)
            _tools.Filters.Dismiss();
        else if (input.Key == Key.Escape && _tools.Navigation.IsOpen)
        {
            _tools.Navigation.Close();
            FocusCurrentSheet();
        }
        else return false;
        input.Handled = true;
        return true;
    }

    private string DisplaySelectionAddress(WorksheetSelection selection, CellAddress anchor) =>
        selection.Areas.Length <= 8 ? string.Join(",", selection.Areas.Select(DisplayRangeAddress)) : DisplayAddress(anchor);

    private string DisplayAddress(CellAddress address) => ReferenceStyle == WorkbookReferenceStyle.R1C1
        ? WorkbookReferences.AbsoluteR1C1(address) : address.ToString();

    private string DisplayRangeAddress(CellRange range)
    {
        if (ReferenceStyle == WorkbookReferenceStyle.A1) return WorksheetSelection.AddressText(range);
        if (range.Top == 0 && range.Bottom == CellAddress.RowCount - 1)
            return range.Left == range.Right ? FormattableString.Invariant($"C{range.Left + 1}") :
                FormattableString.Invariant($"C{range.Left + 1}:C{range.Right + 1}");
        if (range.Left == 0 && range.Right == CellAddress.ColumnCount - 1)
            return range.Top == range.Bottom ? FormattableString.Invariant($"R{range.Top + 1}") :
                FormattableString.Invariant($"R{range.Top + 1}:R{range.Bottom + 1}");
        var first = new CellAddress(range.Top, range.Left);
        var last = new CellAddress(range.Bottom, range.Right);
        return first == last ? DisplayAddress(first) : $"{DisplayAddress(first)}:{DisplayAddress(last)}";
    }

    private void RefreshSelectionSummary(Worksheet sheet, WorksheetSelection selection)
    {
        if (selection.CellCount <= 1 || _calculation is not { } calculation)
        {
            CancelSelectionSummary();
            return;
        }
        var request = (sheet.Id, selection, calculation);
        if (_selectionSummaryRequest == request) return;
        CancelSelectionSummary();
        _selectionSummaryRequest = request;
        _selectionSummaryCancellation = new CancellationTokenSource();
        _ = UpdateSelectionSummaryAsync(request, _selectionSummaryCancellation.Token);
    }

    private void CancelSelectionSummary()
    {
        _selectionSummaryRequest = null;
        var previous = _selectionSummaryCancellation;
        _selectionSummaryCancellation = null;
        previous?.Cancel();
        previous?.Dispose();
        SetSelectionSummary("");
    }

    private async Task UpdateSelectionSummaryAsync((Guid Sheet, WorksheetSelection Selection, WorkbookCalculation Calculation) request,
        CancellationToken token)
    {
        string text;
        string detail;
        try
        {
            await Task.Delay(75, token).ConfigureAwait(false);
            var values = await Task.Run(() => request.Calculation.SummarizeSelection(request.Sheet, request.Selection, cancellationToken: token), token)
                .ConfigureAwait(false);
            text = $"计数 {values.Count:N0}";
            if (values.NumberCount > 0)
                text += $"  ·  平均 {Number(values.Average)}  ·  求和 {Number(values.Sum)}";
            detail = $"{values.IncludedCells:N0} 个可见单元格  ·  数值 {values.NumberCount:N0}";
            if (values.NumberCount > 0) detail += $"  ·  最小 {Number(values.Minimum)}  ·  最大 {Number(values.Maximum)}";
            if (values.ErrorCount > 0) detail += $"  ·  错误 {values.ErrorCount:N0}";
            if (values.UsesCachedValues) detail += "  ·  含源文件缓存";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (InvalidOperationException error)
        {
            text = "无法汇总可见选区";
            detail = error.Message;
        }
        if (token.IsCancellationRequested) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!token.IsCancellationRequested && _selectionSummaryRequest == request) SetSelectionSummary(text, detail);
        });

        static string Number(double? number)
        {
            if (number is not { } value) return "超出数值范围";
            string format = value == 0 || Math.Abs(value) is >= .0001 and < 1e9 ? "0.####" : "G8";
            return value.ToString(format, CultureInfo.CurrentCulture);
        }
    }

    private sealed class NavigationTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private bool _open;
        private int _criterion;
        private string _status = "";
        private CancellationTokenSource? _locating;
        internal NavigationTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() => { if (_open) Close(); else Open(); }, () => owner.ActiveSheet is not null);
            Apply = new(() => _ = ApplyCriterionAsync(), () => _locating is null && owner.ActiveSheet is not null && owner._grid is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Apply { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility StatusVisibility => UiState.Visible(Status.Length != 0);
        public string ApplyLabel => _locating is null ? "选中" : "正在定位…";
        public string Status
        {
            get => _status;
            private set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); }
        }

        public ImmutableArray<string> Choices { get; } =
        [
            "常量", "公式", "空白单元格", "错误值", "仅可见单元格", "批注和备注", "数据验证", "条件格式",
            "最后使用的单元格", "当前数据区域", "当前数组"
        ];
        public int Criterion
        {
            get => _criterion;
            set
            {
                if (value >= 0 && value < Choices.Length && Set(ref _criterion, value))
                {
                    CancelLocation();
                    Status = "";
                }
            }
        }

        internal void Open()
        {
            if (_open || _owner.ActiveSheet is null) return;
            _owner._tools.Search.Close(restoreFocus: false);
            SetOpen(true);
        }

        internal void Close()
        {
            CancelLocation();
            SetOpen(false);
        }
        internal void Refresh()
        {
            if (_owner.ActiveSheet is null) Close();
            Apply.Requery();
            Toggle.Requery();
        }

        private void SetOpen(bool open)
        {
            if (!Set(ref _open, open, nameof(IsOpen))) return;
            Status = "";
            Notify(nameof(Visibility));
        }

        private async Task ApplyCriterionAsync()
        {
            if (!_owner.TryCommitPendingInput() || _owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid ||
                _owner._calculation is not { } calculation) return;
            var scope = grid.SelectionSet;
            var anchor = grid.Anchor;
            var criterion = (WorksheetSelectionCriterion)Criterion;
            var cancellation = _locating = new CancellationTokenSource();
            var token = cancellation.Token;
            Status = "";
            RefreshLocation();
            WorksheetSelection? result = null;
            string? problem = null;
            try
            {
                result = await Task.Run(() => calculation.SelectSpecialCells(sheet.Id, scope, anchor, criterion, token), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                problem = error.Message;
            }
            if (token.IsCancellationRequested) return;
            _ = _owner.Dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_locating, cancellation)) return;
                CancelLocation();
                if (_owner.ActiveSheet?.Id != sheet.Id || !ReferenceEquals(calculation, _owner._calculation) ||
                    !ReferenceEquals(grid, _owner._grid) || !ReferenceEquals(scope, grid.SelectionSet))
                    Status = "工作表或选区已更改，请重新定位。";
                else if (problem is not null) Status = problem;
                else if (result is null || result.IsEmpty) Status = "当前范围没有符合条件的单元格。";
                else
                {
                    try
                    {
                        grid.SelectAreas(result, scroll: true);
                        Close();
                        _owner.FocusCurrentSheet();
                    }
                    catch (InvalidOperationException error) { Status = error.Message; }
                }
            });
        }

        private void CancelLocation()
        {
            if (_locating is not { } pending) return;
            _locating = null;
            pending.Cancel();
            pending.Dispose();
            RefreshLocation();
        }

        private void RefreshLocation()
        {
            Notify(nameof(ApplyLabel));
            Apply.Requery();
        }
    }
}
