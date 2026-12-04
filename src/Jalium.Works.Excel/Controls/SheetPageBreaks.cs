using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Shapes;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private readonly record struct PrintGuide(WorksheetAxis Axis, WorksheetPageBoundary Boundary, CellRange Area,
        Point First, Point Last)
    {
        internal double Distance(Point point) => Axis == WorksheetAxis.Row
            ? point.X >= First.X && point.X <= Last.X ? Math.Abs(point.Y - First.Y) : double.PositiveInfinity
            : point.Y >= First.Y && point.Y <= Last.Y ? Math.Abs(point.X - First.X) : double.PositiveInfinity;
    }

    private sealed class PageBreakTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private ImmutableArray<WorksheetPrintRegion> _regions = [];
        private CancellationTokenSource? _measurement;
        private Worksheet? _sheet;
        private long _revision = -1;
        private BreakDrag? _drag;
        private bool _open;
        private string _status = "";

        internal PageBreakTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePreview, () => owner.ActiveSheet is not null);
            AddRow = new(() => AddSelected(WorksheetAxis.Row), () => CanWrite && Selection.Row > 0);
            AddColumn = new(() => AddSelected(WorksheetAxis.Column), () => CanWrite && Selection.Column > 0);
            RemoveSelected = new(RemoveSelectedBreaks, () => CanWrite && HasSelectedBreak);
            Reset = new(() => Apply(Printing with { ManualRowBreaks = [], ManualColumnBreaks = [] }),
                () => IsOpen && _owner.CanEdit && !_owner.HasSheetGroup && HasBreaks);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand AddRow { get; }
        public WorksCommand AddColumn { get; }
        public WorksCommand RemoveSelected { get; }
        public WorksCommand Reset { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public string Status { get => _status; private set => Set(ref _status, value); }
        private WorksheetPrintSettings Printing => _owner.ActiveSheet?.PrintSettings ?? new WorksheetPrintSettings();
        private CellAddress Selection => _owner._grid?.Anchor ?? default;
        private bool CanWrite => IsOpen && _owner.CanEdit && !_owner.HasSheetGroup && _owner.ActiveSheet is not null &&
            _owner._grid is not null && !Printing.FitToPages;
        private bool HasBreaks => !Printing.ManualRowBreaks.IsEmpty || !Printing.ManualColumnBreaks.IsEmpty;
        private bool HasSelectedBreak => Printing.ManualRowBreaks.BinarySearch(Selection.Row) >= 0 ||
            Printing.ManualColumnBreaks.BinarySearch(Selection.Column) >= 0;

        private void TogglePreview()
        {
            if (IsOpen) { Close(); return; }
            if (!_owner.TryCommitPendingInput()) return;
            _owner._tools.Print.Close();
            IsOpen = true;
            Refresh();
        }

        internal void Close()
        {
            IsOpen = false;
            CancelDrag();
            _measurement?.Cancel();
            _measurement = null;
            _sheet = null;
            _revision = -1;
            _regions = [];
            DrawAll();
            UpdateCommands();
        }

        internal void UpdateCommands()
        {
            Toggle.Requery();
            AddRow.Requery();
            AddColumn.Requery();
            RemoveSelected.Requery();
            Reset.Requery();
        }

        internal void Refresh()
        {
            UpdateCommands();
            if (!IsOpen) return;
            if (_owner.ActiveSheet is not { } sheet || _owner.Session?.Snapshot is not { } snapshot)
            {
                Close();
                return;
            }
            if (_revision == snapshot.Revision && ReferenceEquals(_sheet, sheet)) return;
            CancelDrag();
            if (_sheet?.Id != sheet.Id) _regions = [];
            _sheet = sheet;
            _revision = snapshot.Revision;
            _measurement?.Cancel();
            var request = new CancellationTokenSource();
            _measurement = request;
            Status = "正在计算分页…";
            DrawAll();
            _ = MeasureAsync(snapshot, sheet.Id, request);
        }

        private async Task MeasureAsync(DocumentSnapshot snapshot, Guid sheetId, CancellationTokenSource request)
        {
            ImmutableArray<WorksheetPrintRegion> result = [];
            string? error = null;
            try
            {
                result = await Task.Run(() => DocumentOutput.GetWorksheetPagination(snapshot, sheetId, token: request.Token),
                    request.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception fault) when (fault is not OutOfMemoryException) { error = fault.Message; }
            _ = _owner.Dispatcher.BeginInvoke(() =>
            {
                request.Dispose();
                if (!ReferenceEquals(_measurement, request)) return;
                _measurement = null;
                _regions = result;
                Status = error ?? Summary();
                DrawAll();
            });
        }

        private string Summary()
        {
            int count = _regions.Sum(region => region.PageCount);
            string hint = Printing.FitToPages
                ? "适合页数已启用。按百分比缩放时应用手动分页。"
                : "拖动分隔线调整分页";
            return $"{count} 页  ·  {hint}";
        }

        private void AddSelected(WorksheetAxis axis) => SetBreak(axis, null, axis == WorksheetAxis.Row ? Selection.Row : Selection.Column);

        private void RemoveSelectedBreaks()
        {
            var settings = Printing;
            var selection = Selection;
            Apply(settings with
            {
                ManualRowBreaks = settings.ManualRowBreaks.Remove(selection.Row),
                ManualColumnBreaks = settings.ManualColumnBreaks.Remove(selection.Column)
            });
        }

        private void SetBreak(WorksheetAxis axis, int? original, int index)
        {
            if (!CanWrite) return;
            var settings = Printing;
            var indices = axis == WorksheetAxis.Row ? settings.ManualRowBreaks : settings.ManualColumnBreaks;
            if (original is { } old) indices = indices.Remove(old);
            int slot = indices.BinarySearch(index);
            if (slot < 0) indices = indices.Insert(~slot, index);
            Apply(axis == WorksheetAxis.Row ? settings with { ManualRowBreaks = indices } :
                settings with { ManualColumnBreaks = indices });
        }

        private void Apply(WorksheetPrintSettings print)
        {
            var sheet = _owner.ActiveSheet;
            if (sheet is null || WorksheetPrintSettings.SameValues(sheet.PrintSettings, print) ||
                !_owner.TryCommitPendingInput() || _owner.ActiveSheet?.Id != sheet.Id) return;
            _owner.Execute(new SetWorksheetPrintSettings(sheet.Id, print));
        }

        internal bool PointerDown(CellGrid grid, MouseButtonEventArgs e)
        {
            if (!CanWrite || _measurement is not null || e.ClickCount != 1 || e.KeyboardModifiers != ModifierKeys.None ||
                _owner._panes.FirstOrDefault(pane => pane.Grid == grid) is not { } source) return false;
            var point = e.GetPosition(grid);
            PrintGuide? target = null;
            double nearest = 5;
            foreach (var guide in source.PrintGuides)
            {
                double distance = guide.Distance(point);
                if (distance > nearest || distance == nearest && target?.Boundary.ManualIndex is not null) continue;
                target = guide;
                nearest = distance;
            }
            if (target is not { } selected) return false;
            if (_owner.TryCommitPendingInput() && _measurement is null)
            {
                grid.Focus();
                if (grid.CaptureMouse()) _drag = new(source, selected, point);
            }
            return true;
        }

        internal void PointerMove(object sender, MouseEventArgs e)
        {
            if (_drag is not { } drag || !ReferenceEquals(sender, drag.Pane.Grid)) return;
            if (e.LeftButton != MouseButtonState.Pressed) CancelDrag();
            else UpdateDrag(drag, e.GetPosition(drag.Pane.Grid));
            e.Handled = true;
        }

        internal void PointerUp(object sender, MouseButtonEventArgs e)
        {
            if (_drag is not { } drag || !ReferenceEquals(sender, drag.Pane.Grid)) return;
            UpdateDrag(drag, e.GetPosition(drag.Pane.Grid));
            CancelDrag();
            e.Handled = true;
            if (drag.Destination is { } index && index != drag.Line.Boundary.Index)
                SetBreak(drag.Line.Axis, drag.Line.Boundary.ManualIndex, index);
        }

        internal void CaptureLost(object sender, MouseEventArgs e)
        {
            if (ReferenceEquals(_drag?.Pane.Grid, sender)) CancelDrag();
        }

        internal void PreviewKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && CancelDrag()) e.Handled = true;
        }

        internal bool CancelDrag()
        {
            if (_drag is not { } drag) return false;
            _drag = null;
            if (drag.Pane.Grid.IsMouseCaptured) drag.Pane.Grid.ReleaseMouseCapture();
            Status = Summary();
            DrawAll();
            return true;
        }

        private void UpdateDrag(BreakDrag drag, Point point)
        {
            var grid = drag.Pane.Grid;
            bool rows = drag.Line.Axis == WorksheetAxis.Row;
            int? destination = null;
            if (grid.ContentViewport.Contains(point) &&
                Math.Abs(rows ? point.Y - drag.Start.Y : point.X - drag.Start.X) >= 3)
            {
                int first = rows ? drag.Line.Area.Top : drag.Line.Area.Left;
                int last = rows ? drag.Line.Area.Bottom : drag.Line.Area.Right;
                int count = rows ? grid.VisibleRowsIncludingPartial : grid.VisibleColumnsIncludingPartial;
                double nearest = double.PositiveInfinity;
                for (int slot = 0; slot < count; slot++)
                {
                    int index = rows ? grid.RowAtSlot(slot) : grid.ColumnAtSlot(slot);
                    if (index <= first || index > last) continue;
                    double distance = Math.Abs(rows ? point.Y - grid.RowTopAtSlot(slot) : point.X - grid.ColumnLeftAtSlot(slot));
                    if (distance >= nearest) continue;
                    nearest = distance;
                    destination = index;
                }
            }
            if (drag.Destination == destination) return;
            drag.Destination = destination;
            Status = destination is { } value
                ? rows ? $"第 {value + 1} 行前分页" : $"{CellAddress.ColumnLabel(value)} 列前分页"
                : Summary();
            DrawAll();
        }

        internal void DrawAll()
        {
            foreach (var pane in _owner._panes) Draw(pane);
        }

        internal void Draw(Pane pane)
        {
            pane.PrintGuides.Clear();
            if (pane.Viewport?.PageGuides is not { } layer) return;
            layer.Children.Clear();
            if (!IsOpen || !pane.Visible || _regions.IsEmpty) return;
            var grid = pane.Grid;
            var viewport = grid.ContentViewport;
            if (viewport.IsEmpty) return;
            int rows = grid.VisibleRowsIncludingPartial, columns = grid.VisibleColumnsIncludingPartial;
            foreach (var region in _regions)
            {
                var bounds = Rect.Intersect(grid.VisibleBounds(region.Area, rows, columns), viewport);
                if (bounds.IsEmpty) continue;
                foreach (var line in region.Rows) Add(WorksheetAxis.Row, line, region.Area, bounds);
                foreach (var line in region.Columns) Add(WorksheetAxis.Column, line, region.Area, bounds);
                if (_drag is { Destination: { } index } drag && drag.Line.Area == region.Area)
                    Add(drag.Line.Axis, new(index, index), region.Area, bounds, draft: true);
            }

            void Add(WorksheetAxis axis, WorksheetPageBoundary boundary, CellRange area, Rect bounds, bool draft = false)
            {
                bool row = axis == WorksheetAxis.Row;
                int index = boundary.Index;
                var cells = row ? new CellRange(new(index, area.Left), new(index, area.Right)) :
                    new CellRange(new(area.Top, index), new(area.Bottom, index));
                var edge = grid.VisibleBounds(cells, rows, columns);
                if (edge.IsEmpty) return;
                double offset = row ? edge.Top : edge.Left;
                if (row ? offset <= viewport.Top || offset >= viewport.Bottom : offset <= viewport.Left || offset >= viewport.Right) return;
                var from = row ? new Point(bounds.Left, offset) : new Point(offset, bounds.Top);
                var to = row ? new Point(bounds.Right, offset) : new Point(offset, bounds.Bottom);
                string style = draft ? "Works.PrintGuideDraft" :
                    boundary.ManualIndex.HasValue ? "Works.PrintGuideManual" : "Works.PrintGuideAutomatic";
                layer.Children.Add(new Line { X1 = from.X, Y1 = from.Y, X2 = to.X, Y2 = to.Y,
                    Style = layer.TryFindResource(style) as Style });
                if (!draft) pane.PrintGuides.Add(new(axis, boundary, area, from, to));
            }
        }

        private sealed class BreakDrag(Pane pane, PrintGuide guide, Point start)
        {
            internal Pane Pane { get; } = pane;
            internal PrintGuide Line { get; } = guide;
            internal Point Start { get; } = start;
            internal int? Destination { get; set; }
        }
    }
}
