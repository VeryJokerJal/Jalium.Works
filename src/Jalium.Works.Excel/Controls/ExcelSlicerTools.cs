using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class SlicerConnectionOption(WorkbookSlicerConnection connection, string title, bool selected, Action changed) : Bindable
    {
        private bool? _selected = selected;
        public WorkbookSlicerConnection Connection { get; } = connection;
        public string Title { get; } = title;
        public bool? Selected
        {
            get => _selected;
            set { if (Set(ref _selected, value)) changed(); }
        }
    }

    private sealed class SlicerTools : Bindable
    {
        private static readonly string[] Kinds = ["切片器", "时间线"];
        private static readonly string[] Styles = ["绿", "蓝", "紫"];
        private readonly ExcelEditor _owner;
        private WorkbookSlicerConnection? _target;
        private Guid? _slicerId, _viewId;
        private ImmutableArray<string> _fields = [];
        private ImmutableArray<SlicerConnectionOption> _connections = [];
        private bool _open;
        private int _kind, _field = -1, _style, _columns = 2;
        private string _caption = "", _from = "", _to = "";

        internal SlicerTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(OpenOrClose, () => owner.CanEdit && owner.ActiveSheet is { IsChartSheet: false });
            Apply = new(ApplyDraft, () => owner.CanEdit && (_slicerId is not null || _field >= 0) &&
                _connections.Any(item => item.Selected == true));
            Delete = new(Remove, () => owner.CanEdit && _slicerId is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Delete { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility ExistingVisibility => UiState.Visible(_slicerId is not null);
        public Visibility SourceVisibility => UiState.Visible(_slicerId is null);
        public Visibility TimelineVisibility => UiState.Visible(_kind == (int)WorkbookSlicerKind.Timeline);
        public Visibility ColumnVisibility => UiState.Visible(_kind != (int)WorkbookSlicerKind.Timeline);
        public string Heading => _slicerId is null ? "插入筛选控件" : "筛选控件设置";
        public string ApplyLabel => _slicerId is null ? "插入" : "应用设置";
        public IReadOnlyList<string> KindLabels => Kinds;
        public IReadOnlyList<string> StyleLabels => Styles;
        public IReadOnlyList<string> ColumnLabels { get; } = ["1 列", "2 列", "3 列", "4 列"];
        public ImmutableArray<string> Fields => _fields;
        public ImmutableArray<SlicerConnectionOption> Connections => _connections;
        public string Caption { get => _caption; set => Set(ref _caption, value); }
        public string From { get => _from; set => Set(ref _from, value); }
        public string To { get => _to; set => Set(ref _to, value); }
        public int StyleIndex { get => _style; set { if ((uint)value < Styles.Length) Set(ref _style, value); } }
        public int ColumnIndex { get => _columns - 1; set { if (value is >= 0 and < 4 && Set(ref _columns, value + 1)) Notify(nameof(ColumnIndex)); } }

        public int KindIndex
        {
            get => _kind;
            set
            {
                if (_slicerId is not null || (uint)value >= Kinds.Length || !Set(ref _kind, value)) return;
                ReadFields();
                Notify(nameof(TimelineVisibility)); Notify(nameof(ColumnVisibility));
            }
        }

        public int FieldIndex
        {
            get => _field;
            set
            {
                if (_slicerId is not null || (uint)value >= (uint)_fields.Length || !Set(ref _field, value)) return;
                Caption = _fields[value];
                FillConnections(_fields[value], []);
            }
        }

        internal void Close()
        {
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        internal void OpenExisting(WorkbookSlicer slicer, WorksheetSlicerView view)
        {
            _slicerId = slicer.Id;
            _viewId = view.Id;
            _target = slicer.Connections[0];
            Set(ref _kind, (int)slicer.Kind, nameof(KindIndex));
            Set(ref _style, view.Style switch { "SlicerStyleLight2" or "TimeSlicerStyleLight2" => 1,
                "SlicerStyleDark3" or "TimeSlicerStyleLight3" => 2, _ => 0 }, nameof(StyleIndex));
            ColumnIndex = Math.Clamp(view.Columns, 1, 4) - 1;
            Caption = view.Caption;
            From = DateText(slicer.DateRange?.Start);
            To = DateText(slicer.DateRange?.End);
            FillConnections(slicer.Field, slicer.Connections);
            Show();
        }

        private void OpenOrClose()
        {
            if (_open) { Close(); return; }
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            _target = sheet.PivotAt(grid.Anchor) is { } pivot ? new(sheet.Id, pivot.Definition.Id, WorkbookSlicerTargetKind.PivotTable) :
                sheet.Tables.FirstOrDefault(table => table.Range.Contains(grid.Anchor)) is { } list ?
                    new(sheet.Id, list.Id, WorkbookSlicerTargetKind.Table) : null;
            if (_target is null)
            {
                var match = _owner._workbook?.Slicers.SelectMany(slicer => slicer.Views.Select(view => (slicer, view)))
                    .FirstOrDefault(item => item.view.SheetId == sheet.Id);
                if (match is { slicer: not null, view: not null }) OpenExisting(match.Value.slicer, match.Value.view);
                else _owner.SetStatus("请先选中一张结构化表格或数据透视表。");
                return;
            }
            _slicerId = _viewId = null;
            Set(ref _kind, 0, nameof(KindIndex));
            Set(ref _style, 0, nameof(StyleIndex));
            ColumnIndex = 1;
            From = To = "";
            ReadFields();
            Show();
        }

        private void Show()
        {
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Pivots.Close(); tools.Tables.Close(); tools.Filters.Close(); tools.Validation.Close(); tools.Conditions.Close();
            tools.Print.Close(); tools.Cleanup.Close(); tools.Charts.Close(); tools.CloseAnnotations();
            tools.Audit.Close(); tools.Outline.Close(); tools.GoalSeek.Close(); tools.ArrayFormulas.Close(); tools.Sparklines.Close();
            Set(ref _open, true, nameof(IsOpen));
            Notify(nameof(Visibility)); Notify(nameof(Heading)); Notify(nameof(ApplyLabel)); Notify(nameof(ExistingVisibility));
            Notify(nameof(SourceVisibility)); Notify(nameof(TimelineVisibility)); Notify(nameof(ColumnVisibility));
            Apply.Requery(); Delete.Requery();
        }

        private void ReadFields()
        {
            _fields = _target is { } target && _owner._workbook is { } workbook
                ? WorkbookSlicers.SourceFields(workbook, target, (WorkbookSlicerKind)_kind) : [];
            Notify(nameof(Fields));
            Set(ref _field, _fields.IsEmpty ? -1 : 0, nameof(FieldIndex));
            Caption = _field >= 0 ? _fields[_field] : "";
            FillConnections(Caption, []);
        }

        private void FillConnections(string field, ImmutableArray<WorkbookSlicerConnection> selected)
        {
            _connections = _target is { } target && _owner._workbook is { } workbook && field.Length > 0
                ? [.. WorkbookSlicers.CompatibleConnections(workbook, target, field, (WorkbookSlicerKind)_kind)
                    .Select(connection => new SlicerConnectionOption(connection, TargetTitle(workbook, connection),
                        selected.IsEmpty ? connection == target : selected.Contains(connection), Apply.Requery))] : [];
            Notify(nameof(Connections));
            Apply.Requery();
        }

        private void ApplyDraft()
        {
            if (!_owner.TryCommitPendingInput() || _owner._workbook is not { } workbook || _target is not { } target) return;
            try
            {
                var links = _connections.Where(item => item.Selected == true).Select(item => item.Connection).ToImmutableArray();
                var prior = _slicerId is { } id ? WorkbookSlicers.Find(workbook, id) : null;
                if (links.IsEmpty || prior is null && _field < 0) return;
                var slicerId = prior?.Id ?? Guid.NewGuid();
                var kind = (WorkbookSlicerKind)_kind;
                var slicer = prior ?? new WorkbookSlicer(slicerId, "Slicer_" + slicerId.ToString("N"), _fields[_field], kind, links);
                var placement = prior?.Views.FirstOrDefault(view => view.Id == _viewId) ?? Placement(target, kind, workbook);
                string style = kind == WorkbookSlicerKind.Timeline
                    ? _style switch { 1 => "TimeSlicerStyleLight2", 2 => "TimeSlicerStyleLight3", _ => "TimeSlicerStyleLight4" }
                    : _style switch { 1 => "SlicerStyleLight2", 2 => "SlicerStyleDark3", _ => "SlicerStyleLight4" };
                var view = placement with { Caption = string.IsNullOrWhiteSpace(Caption) ? slicer.Field : Caption.Trim(), Style = style, Columns = _columns };
                var views = slicer.Views.Contains(placement) ? slicer.Views.Replace(placement, view) : slicer.Views.Add(view);
                var next = slicer with { Connections = links, Views = views, DateRange = kind == WorkbookSlicerKind.Timeline ? ReadDates() : null };
                if (!_owner.Execute(new SetWorkbookSlicer(next.Id, next))) return;
                Close();
                _owner.SetStatus(prior is null ? "已插入筛选控件。" : "已更新筛选控件。");
            }
            catch (Exception error) when (error is WorksheetPivotException or InvalidDataException)
            {
                _owner.SetStatus(error.Message);
            }
        }

        private WorksheetSlicerView Placement(WorkbookSlicerConnection link, WorkbookSlicerKind kind, WorkbookDocument workbook)
        {
            var target = WorkbookSlicers.Resolve(workbook, link) ?? throw new WorksheetPivotException("所选报表已移动。");
            var range = target.Pivot?.Output ?? target.Table!.Range;
            var anchor = new CellAddress(Math.Min(range.Top, CellAddress.RowCount - 1), Math.Min(range.Right + 2, CellAddress.ColumnCount - 1));
            var id = Guid.NewGuid();
            bool timeline = kind == WorkbookSlicerKind.Timeline;
            var bounds = new WorksheetChartAnchor(new(anchor), Width: (timeline ? 408 : 244) * 9525L,
                Height: (timeline ? 195 : 224) * 9525L, Behavior: WorksheetChartAnchorBehavior.MoveOnly);
            return new(id, link.SheetId, "Filter_" + id.ToString("N"), Caption, bounds);
        }

        private WorkbookTimelineRange? ReadDates()
        {
            if (string.IsNullOrWhiteSpace(From) && string.IsNullOrWhiteSpace(To)) return null;
            if (!DateOnly.TryParseExact(From.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var begin) ||
                !DateOnly.TryParseExact(To.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || begin > end)
                throw new WorksheetPivotException("请输入有效的起止日期，格式为 YYYY-MM-DD。");
            return new(begin, end);
        }

        private void Remove()
        {
            if (_slicerId is { } id && _owner.TryCommitPendingInput() && _owner.Execute(new SetWorkbookSlicer(id, null))) Close();
        }

        private static string DateText(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

        private static string TargetTitle(WorkbookDocument workbook, WorkbookSlicerConnection link)
        {
            var target = WorkbookSlicers.Resolve(workbook, link)!;
            return target.Sheet.Name + " · " + (target.Pivot?.Definition.Name ?? target.Table!.Name);
        }
    }
}
