using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private void RefreshSlicerCards(Pane pane, Canvas overlay, Worksheet? sheet, WorksheetGridLayout? layout, Rect viewport)
    {
        var visible = new HashSet<Guid>();
        if (_workbook is { } workbook && sheet is not null && layout is not null && !viewport.IsEmpty)
            foreach (var slicer in workbook.Slicers)
                foreach (var view in slicer.Views.Where(item => item.SheetId == sheet.Id))
                {
                    var bounds = pane.Grid.ProjectSheetBounds(layout.ChartBounds(view.Anchor));
                    if (bounds.IsEmpty || bounds.Left >= viewport.Right || bounds.Right <= viewport.Left ||
                        bounds.Top >= viewport.Bottom || bounds.Bottom <= viewport.Top) continue;
                    visible.Add(view.Id);
                    if (!pane.SlicerCards.TryGetValue(view.Id, out var card))
                    {
                        var model = new SlicerCardModel(this, slicer, view);
                        card = new WorksheetSlicerCard { DataContext = model };
                        pane.SlicerCards.Add(view.Id, card);
                        overlay.Children.Add(card);
                    }
                    try { ((SlicerCardModel)card.DataContext!).Update(workbook, slicer, view); }
                    catch (WorksheetPivotException error) { SetStatus(error.Message); }
                    AutomationProperties.SetName(card, view.Caption);
                    Canvas.SetLeft(card, bounds.Left);
                    Canvas.SetTop(card, bounds.Top);
                    card.Width = bounds.Width;
                    card.Height = bounds.Height;
                    Panel.SetZIndex(card, 20_100);
                }
        foreach (var id in pane.SlicerCards.Keys.Where(id => !visible.Contains(id)).ToArray())
        {
            overlay.Children.Remove(pane.SlicerCards[id]);
            pane.SlicerCards.Remove(id);
        }
    }

    private sealed record SlicerTile(string Text, FormulaValue Value, WorkbookTimelineRange? Period, bool Selected, bool HasData)
    {
        public WorksCommand? Command { get; init; }
        public Brush? Tint { get; init; }
        public Brush? Accent { get; init; }
    }

    private sealed class SlicerCardModel : Bindable
    {
        private const int MemberPage = 24;
        private const int PeriodPage = 4;
        private readonly ExcelEditor _owner;
        private WorkbookDocument? _loadedWorkbook;
        private WorkbookSlicer _slicer;
        private WorksheetSlicerView _view;
        private WorkbookSlicerState? _state;
        private ImmutableArray<SlicerTile> _items = [];
        private bool _multi;
        private int _page, _pageCount = 1;

        internal SlicerCardModel(ExcelEditor owner, WorkbookSlicer slicer, WorksheetSlicerView view)
        {
            _owner = owner;
            _slicer = slicer;
            _view = view;
            Choose = new(Pick, _ => owner.CanEdit);
            Clear = new(() => Apply(_slicer with { SelectedItems = [], DateRange = null }), () => owner.CanEdit && _slicer.IsFiltered);
            Configure = new(() => owner._tools.Slicers.OpenExisting(_slicer, _view), () => owner.CanEdit);
            ToggleMultiple = new(() =>
            {
                _multi = !_multi;
                Notify(nameof(Multiple));
            }, () => owner.CanEdit);
            Previous = new(() => { _page--; BuildPage(); }, () => _page > 0);
            Next = new(() => { _page++; BuildPage(); }, () => _page + 1 < _pageCount);
        }

        public WorksCommand Choose { get; }
        public WorksCommand Clear { get; }
        public WorksCommand Configure { get; }
        public WorksCommand ToggleMultiple { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public string Caption => _view.Caption;
        public Visibility HeaderVisibility => UiState.Visible(_view.ShowHeader);
        public Visibility TimelineVisibility => UiState.Visible(_slicer.Kind == WorkbookSlicerKind.Timeline);
        public Visibility PageVisibility => UiState.Visible(_pageCount > 1);
        public string PageText => $"{_page + 1} / {_pageCount}";
        public string MultipleLabel => _slicer.Kind == WorkbookSlicerKind.Timeline ? "延展区间" : "多选";
        public bool Multiple => _multi;
        public int Columns => _slicer.Kind == WorkbookSlicerKind.Timeline ? 4 : _view.Columns;
        public IReadOnlyList<string> Units { get; } = ["年", "季度", "月", "日"];
        public ImmutableArray<SlicerTile> Items => _items;
        public string Summary => _slicer.Kind == WorkbookSlicerKind.Members
            ? _slicer.SelectedItems.IsEmpty ? "全部项目" : $"已选 {_slicer.SelectedItems.Length} 项"
            : _slicer.DateRange is { } range ? $"{range.Start:yyyy/MM/dd} – {range.End:yyyy/MM/dd}" : "全部日期";
        public bool CanWrite => _owner.CanEdit;

        public Brush Accent => _view.Style switch
        {
            "SlicerStyleLight2" or "TimeSlicerStyleLight2" => new SolidColorBrush(Color.FromRgb(38, 90, 145)),
            "SlicerStyleDark3" or "TimeSlicerStyleLight3" => new SolidColorBrush(Color.FromRgb(87, 65, 148)),
            _ => new SolidColorBrush(Color.FromRgb(30, 102, 76))
        };
        public Brush SelectionFill => _view.Style switch
        {
            "SlicerStyleLight2" or "TimeSlicerStyleLight2" => new SolidColorBrush(Color.FromRgb(226, 236, 248)),
            "SlicerStyleDark3" or "TimeSlicerStyleLight3" => new SolidColorBrush(Color.FromRgb(237, 232, 249)),
            _ => new SolidColorBrush(Color.FromRgb(222, 239, 231))
        };

        public int UnitIndex
        {
            get => (int)_view.Unit;
            set
            {
                if ((uint)value >= Units.Count || value == UnitIndex) return;
                Apply(_slicer with { Views = _slicer.Views.Replace(_view, _view with { Unit = (WorkbookTimelineUnit)value }) });
            }
        }

        internal void Update(WorkbookDocument workbook, WorkbookSlicer slicer, WorksheetSlicerView view)
        {
            if (ReferenceEquals(workbook, _loadedWorkbook) && _view == view) return;
            var state = WorkbookSlicers.State(workbook, slicer.Id);
            bool resetPage = _state is null || _view.Unit != view.Unit;
            _loadedWorkbook = workbook;
            _slicer = slicer;
            _view = view;
            _state = state;
            if (resetPage) _page = 0;
            Notify(nameof(Caption)); Notify(nameof(HeaderVisibility)); Notify(nameof(TimelineVisibility)); Notify(nameof(UnitIndex));
            Notify(nameof(Columns)); Notify(nameof(Accent)); Notify(nameof(SelectionFill)); Notify(nameof(Summary)); Notify(nameof(CanWrite));
            BuildPage();
            Choose.Requery(); Configure.Requery(); Clear.Requery(); ToggleMultiple.Requery();
        }

        private void BuildPage()
        {
            if (_state is not { } state) return;
            if (_slicer.Kind == WorkbookSlicerKind.Members)
            {
                _pageCount = Math.Max(1, (state.Items.Length + MemberPage - 1) / MemberPage);
                _page = Math.Clamp(_page, 0, _pageCount - 1);
                _items = [.. state.Items.Skip(_page * MemberPage).Take(MemberPage).Select(item =>
                    new SlicerTile(item.Value.Kind == FormulaValueKind.Blank ? "（空白）" : item.Value.Display(),
                        item.Value, null, _slicer.IsFiltered && item.IsSelected, item.HasData))];
            }
            else if (state.AvailableDates is { } dates)
            {
                int first = PeriodIndex(dates.Start, _view.Unit), last = PeriodIndex(dates.End, _view.Unit);
                _pageCount = Math.Max(1, (last - first + PeriodPage) / PeriodPage);
                _page = Math.Clamp(_page, 0, _pageCount - 1);
                int position = first + _page * PeriodPage;
                _items = [.. Enumerable.Range(position, Math.Min(PeriodPage, last - position + 1))
                    .Select(index => PeriodTile(index, _view.Unit, _slicer.DateRange))];
            }
            else _items = [];
            var tint = SelectionFill;
            var ink = Accent;
            _items = [.. _items.Select(item => item with { Command = Choose, Tint = tint, Accent = ink })];
            Notify(nameof(Items)); Notify(nameof(PageVisibility)); Notify(nameof(PageText));
            Previous.Requery(); Next.Requery();
        }

        private void Pick(object? parameter)
        {
            if (parameter is not SlicerTile tile || _state is not { } state) return;
            if (tile.Period is { } period)
            {
                if (Multiple && _slicer.DateRange is { } active)
                    period = new(period.Start < active.Start ? period.Start : active.Start, period.End > active.End ? period.End : active.End);
                Apply(_slicer with { DateRange = period });
                return;
            }
            if (!Multiple)
            {
                Apply(_slicer with { SelectedItems = [tile.Value] });
                return;
            }
            var selected = _slicer.SelectedItems.IsEmpty
                ? state.Items.Where(item => item.HasData).Select(item => item.Value).ToImmutableArray() : _slicer.SelectedItems;
            var equality = new WorkbookPivots.MemberComparer();
            int index = selected.IndexOf(tile.Value, equality);
            selected = index < 0 ? selected.Add(tile.Value) : selected.RemoveAt(index);
            Apply(_slicer with { SelectedItems = selected });
        }

        private void Apply(WorkbookSlicer revised)
        {
            if (_owner.CanEdit && _owner.TryCommitPendingInput()) _owner.Execute(new SetWorkbookSlicer(_slicer.Id, revised));
        }

        private static int PeriodIndex(DateOnly day, WorkbookTimelineUnit unit) => unit switch
        {
            WorkbookTimelineUnit.Year => day.Year - 1,
            WorkbookTimelineUnit.Quarter => (day.Year - 1) * 4 + (day.Month - 1) / 3,
            WorkbookTimelineUnit.Month => (day.Year - 1) * 12 + day.Month - 1,
            _ => day.DayNumber
        };

        private static SlicerTile PeriodTile(int index, WorkbookTimelineUnit unit, WorkbookTimelineRange? selection)
        {
            DateOnly start;
            DateOnly end;
            string label;
            switch (unit)
            {
                case WorkbookTimelineUnit.Year:
                    start = new(index + 1, 1, 1);
                    end = new(index + 1, 12, 31);
                    label = start.ToString("yyyy年", CultureInfo.InvariantCulture);
                    break;
                case WorkbookTimelineUnit.Quarter:
                    int quarter = index % 4 + 1;
                    start = new(index / 4 + 1, (quarter - 1) * 3 + 1, 1);
                    end = new(start.Year, quarter * 3, DateTime.DaysInMonth(start.Year, quarter * 3));
                    label = $"{start.Year} Q{quarter}";
                    break;
                case WorkbookTimelineUnit.Month:
                    start = new(index / 12 + 1, index % 12 + 1, 1);
                    end = new(start.Year, start.Month, DateTime.DaysInMonth(start.Year, start.Month));
                    label = start.ToString("yy年M月", CultureInfo.InvariantCulture);
                    break;
                default:
                    start = end = DateOnly.FromDayNumber(index);
                    label = start.ToString("M/d", CultureInfo.InvariantCulture);
                    break;
            }
            return new(label, default, new(start, end),
                selection is { } range && start <= range.End && end >= range.Start, true);
        }
    }
}
