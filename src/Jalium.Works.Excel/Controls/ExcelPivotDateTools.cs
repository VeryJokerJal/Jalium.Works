using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

[TemplatePart(Name = "PART_PivotDateOptions", Type = typeof(FrameworkElement))]
public partial class ExcelEditor
{
    private void RevealPivotDateOptions() => Dispatcher.BeginInvoke(() =>
    {
        if (GetTemplateChild("PART_PivotDateOptions") is FrameworkElement { IsVisible: true } options)
        {
            options.UpdateLayout();
            options.BringIntoView();
        }
    });

    private sealed partial class PivotTools
    {
        private static readonly string[] DateUnitProperties =
            [nameof(GroupSeconds), nameof(GroupMinutes), nameof(GroupHours), nameof(GroupDays), nameof(GroupMonths), nameof(GroupQuarters), nameof(GroupYears)];
        private static readonly string[] DateBoundFormats =
            ["yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];
        private WorkbookPivotCache? _fieldCache;
        private ImmutableArray<WorkbookPivotDateGroup> _dateGroups = [];
        private ImmutableArray<WorkbookPivotMember> _draftCollapsed = [];
        private Dictionary<int, WorkbookPivotDateGroup> _dateSlots = [];
        private int _dateField = -1, _dateUnits;
        private bool _dateOptionsOpen;
        private string _dateStart = "", _dateEnd = "", _dayInterval = "1";

        public WorksCommand DateOptions { get; }
        public WorksCommand GroupDates { get; }
        public WorksCommand UngroupDates { get; }
        public Visibility DateGroupVisibility => UiState.Visible(_dateField >= 0);
        public Visibility DateOptionsVisibility => UiState.Visible(DateOptionsOpen && _dateField >= 0);
        public Visibility UngroupVisibility => UiState.Visible(HasDateGroups());
        public Visibility DayIntervalVisibility => UiState.Visible(_dateUnits == UnitBit(WorkbookPivotDateUnit.Days));
        public string DateFieldName => _dateField >= 0 && _cache is { } cache ? cache.Fields[_dateField] : "";
        public string DateStart { get => _dateStart; set => Set(ref _dateStart, value); }
        public string DateEnd { get => _dateEnd; set => Set(ref _dateEnd, value); }
        public string DayInterval { get => _dayInterval; set => Set(ref _dayInterval, value); }

        public bool DateOptionsOpen
        {
            get => _dateOptionsOpen;
            private set { if (Set(ref _dateOptionsOpen, value)) Notify(nameof(DateOptionsVisibility)); }
        }

        public bool GroupSeconds { get => HasUnit(WorkbookPivotDateUnit.Seconds); set => SetUnit(WorkbookPivotDateUnit.Seconds, value); }
        public bool GroupMinutes { get => HasUnit(WorkbookPivotDateUnit.Minutes); set => SetUnit(WorkbookPivotDateUnit.Minutes, value); }
        public bool GroupHours { get => HasUnit(WorkbookPivotDateUnit.Hours); set => SetUnit(WorkbookPivotDateUnit.Hours, value); }
        public bool GroupDays { get => HasUnit(WorkbookPivotDateUnit.Days); set => SetUnit(WorkbookPivotDateUnit.Days, value); }
        public bool GroupMonths { get => HasUnit(WorkbookPivotDateUnit.Months); set => SetUnit(WorkbookPivotDateUnit.Months, value); }
        public bool GroupQuarters { get => HasUnit(WorkbookPivotDateUnit.Quarters); set => SetUnit(WorkbookPivotDateUnit.Quarters, value); }
        public bool GroupYears { get => HasUnit(WorkbookPivotDateUnit.Years); set => SetUnit(WorkbookPivotDateUnit.Years, value); }

        private static int UnitBit(WorkbookPivotDateUnit unit) => 1 << (int)unit;
        private bool HasUnit(WorkbookPivotDateUnit unit) => (_dateUnits & UnitBit(unit)) != 0;
        private bool HasDateGroups() => _dateField >= 0 && _dateGroups.Any(group => group.SourceField == _dateField);

        private void SetUnit(WorkbookPivotDateUnit unit, bool use)
        {
            if (HasUnit(unit) == use) return;
            _dateUnits ^= UnitBit(unit);
            Notify(DateUnitProperties[(int)unit]);
            Notify(nameof(DayIntervalVisibility));
            GroupDates.Requery();
        }

        private void ResetDateDraft(WorkbookPivotDefinition? definition)
        {
            _dateGroups = definition?.DateGroups ?? [];
            _draftCollapsed = definition?.CollapsedMembers ?? [];
            _fieldCache = _cache is { } cache && definition is not null ? WorkbookPivots.LayoutCache(definition, cache) : _cache;
            _dateSlots = WorkbookPivots.DateFieldSlots(_dateGroups, _cache?.Fields.Length ?? 0);
            _dateField = -1;
            DateOptionsOpen = false;
        }

        private void SyncDateOptions()
        {
            int source = -1;
            if (FieldSelection is { } selected && _cache is { } cache)
            {
                int index = _fieldLayout.FieldAt(selected);
                if (_dateSlots.TryGetValue(index, out var group)) source = group.SourceField;
                else if (cache.DateFields.Contains(index) || _dateGroups.Any(item => item.SourceField == index)) source = index;
            }
            if (_dateField != source)
            {
                _dateField = source;
                ReadDateOptions();
                if (source < 0) DateOptionsOpen = false;
            }
            Notify(nameof(DateFieldName));
            Notify(nameof(DateGroupVisibility));
            Notify(nameof(DateOptionsVisibility));
            Notify(nameof(UngroupVisibility));
            RequeryDateOptions();
        }

        private void ReadDateOptions()
        {
            var groups = _dateGroups.Where(group => group.SourceField == _dateField).ToArray();
            _dateUnits = groups.Length == 0 ? UnitBit(WorkbookPivotDateUnit.Years) | UnitBit(WorkbookPivotDateUnit.Months) :
                groups.Aggregate(0, (units, group) => units | UnitBit(group.Unit));
            foreach (string name in DateUnitProperties) Notify(name);
            Notify(nameof(DayIntervalVisibility));
            DateStart = BoundText(groups.FirstOrDefault()?.Start);
            DateEnd = BoundText(groups.FirstOrDefault()?.End);
            DayInterval = (groups.FirstOrDefault(group => group.Unit == WorkbookPivotDateUnit.Days)?.DayInterval ?? 1)
                .ToString(CultureInfo.InvariantCulture);
        }

        private void ToggleDateOptions()
        {
            DateOptionsOpen = !DateOptionsOpen;
            if (DateOptionsOpen)
            {
                AxisRulesOpen = CalculationOpen = false;
                _owner.RevealPivotDateOptions();
            }
        }

        private void RequeryDateOptions()
        {
            DateOptions.Requery();
            GroupDates.Requery();
            UngroupDates.Requery();
        }

        private void ChangeDateGroups(bool clear)
        {
            if (_cache is not { } cache || _dateField < 0) return;
            try
            {
                WorkbookPivotDateGrouping? grouping = null;
                if (!clear)
                {
                    int days = 1;
                    if (DayIntervalVisibility == Visibility.Visible &&
                        (!int.TryParse(DayInterval, NumberStyles.Integer, CultureInfo.InvariantCulture, out days) || days is < 1 or > 32767))
                        throw new WorksheetPivotException("请输入 1 至 32767 之间的天数间隔。");
                    grouping = new([.. Enum.GetValues<WorkbookPivotDateUnit>().Where(HasUnit)])
                    {
                        Start = ParseBound(DateStart), End = ParseBound(DateEnd), DayInterval = days
                    };
                }
                int source = _dateField;
                var definition = WorkbookPivots.ConfigureDateGrouping(Draft(), cache, source, grouping);
                _fieldLayout = PivotFieldLayout.From(definition);
                ResetReportOptions(definition.ReportLayout);
                ResetDateDraft(definition);
                ResetAxisDraft(definition);
                PublishFieldLayout(new(PivotFieldArea.Source, source));
                Status = clear ? "已取消日期分组。应用透视表以更新工作表。" : "已安排日期字段。应用透视表以更新工作表。";
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }

        private static DateTime? ParseBound(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (DateTime.TryParseExact(text.Trim(), DateBoundFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return date;
            throw new WorksheetPivotException("日期格式为 YYYY-MM-DD，可附加 HH:mm:ss。留空使用自动边界。");
        }

        private static string BoundText(DateTime? value) => value is not { } date ? "" :
            date.ToString(date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
    }
}
