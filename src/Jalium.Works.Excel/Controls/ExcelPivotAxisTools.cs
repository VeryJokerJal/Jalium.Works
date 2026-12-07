using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;
using Operator = Jalium.Works.Engine.WorkbookPivotFilterOperator;

namespace Jalium.Works.Excel;

[TemplatePart(Name = "PART_PivotAxisRules", Type = typeof(FrameworkElement))]
public partial class ExcelEditor
{
    private void RevealPivotAxisRules() => Dispatcher.BeginInvoke(() =>
    {
        if (GetTemplateChild("PART_PivotAxisRules") is FrameworkElement { IsVisible: true } rules)
        {
            rules.UpdateLayout();
            rules.BringIntoView();
        }
    });

    private sealed partial class PivotTools
    {
        private static readonly string[] SortNames = ["当前顺序", "标签升序", "标签降序", "汇总值升序", "汇总值降序"];
        private static readonly string[] ComparisonNames =
            ["不限", "等于", "不等于", "小于", "小于或等于", "大于", "大于或等于", "介于", "不介于"];
        private static readonly string[] LabelConditions =
            [.. ComparisonNames, "开头为", "开头不为", "结尾为", "结尾不为", "包含", "不包含"];
        private static readonly string[] ValueConditions =
            [.. ComparisonNames, "前 N 项", "后 N 项", "最高累计百分比", "最低累计百分比", "由高到低累计", "由低到高累计"];
        private static readonly WorkbookPivots.MemberComparer SortMembers = new();
        private WorkbookPivotAxisOptions? _axisOptions;
        private PivotFieldLayout _rulesLayout = PivotFieldLayout.Empty;
        private ImmutableArray<string> _ruleMeasures = [];
        private ImmutableArray<ImmutableArray<FormulaValue>> _ruleScopes = [[]];
        private ImmutableArray<string> _ruleScopeNames = ["整行或整列汇总"];
        private bool _rulesOpen, _readRule, _isDateRule, _wholeDayRule = true;
        private int _ruleField = -1, _ruleMode, _sortIndex, _ruleMeasureIndex = -1, _conditionIndex, _ruleScopeIndex;
        private string _ruleStart = "", _ruleEnd = "";

        public WorksCommand AxisRules { get; }
        public WorksCommand AxisRuleMode { get; }
        public WorksCommand SetAxisRule { get; }
        public WorksCommand RestorePivotItems { get; }

        public bool AxisRulesOpen
        {
            get => _rulesOpen;
            private set { if (Set(ref _rulesOpen, value)) Notify(nameof(AxisRuleCardVisibility)); }
        }

        public bool? ShowItemsWithoutData
        {
            get => _axisOptions?.ShowItemsWithoutData.Contains(_ruleField) == true;
            set
            {
                if (value is not { } show || _ruleField < 0 || show == ShowItemsWithoutData) return;
                var options = _axisOptions ?? new();
                try
                {
                    var fields = show ? options.ShowItemsWithoutData.Add(_ruleField) : options.ShowItemsWithoutData.Remove(_ruleField);
                    PublishAxisDraft(options with { ShowItemsWithoutData = fields }, "应用布局以更新无数据的项目。");
                }
                catch (WorksheetPivotException error)
                {
                    Notify(nameof(ShowItemsWithoutData));
                    Status = error.Message;
                }
            }
        }

        public bool SortRuleMode => _ruleMode == 0;
        public bool LabelRuleMode => _ruleMode == 1;
        public bool ValueRuleMode => _ruleMode == 2;
        public bool HasRuleMeasures => !_ruleMeasures.IsEmpty;
        public string LabelRuleTitle => DateRule ? "日期" : "标签";
        public string RuleContext => _ruleField < 0 || _fieldCache is not { } cache ? "" :
            (_fieldLayout.Rows.Contains(_ruleField) ? "行 · " : "列 · ") + cache.Fields[_ruleField];
        public Visibility AxisRuleContextVisibility => UiState.Visible(_ruleField >= 0);
        public Visibility AxisRuleCardVisibility => UiState.Visible(AxisRulesOpen && _ruleField >= 0);
        public Visibility SortRuleVisibility => UiState.Visible(SortRuleMode);
        public Visibility FilterRuleVisibility => UiState.Visible(!SortRuleMode);
        public Visibility RuleMeasureVisibility => UiState.Visible(SortRuleMode && RuleSortIndex >= 3 || ValueRuleMode);
        public Visibility RuleScopeVisibility => UiState.Visible(SortRuleMode && RuleSortIndex >= 3 && _ruleScopes.Length > 1);
        public Visibility RuleInputVisibility => UiState.Visible(!SortRuleMode && RuleConditionIndex > 0);
        public Visibility RuleUpperVisibility => UiState.Visible(RuleConditionIndex is 7 or 8);
        public Visibility WholeDaysVisibility => UiState.Visible(LabelRuleMode && DateRule && RuleConditionIndex > 0);
        public Visibility RestoreItemsVisibility => UiState.Visible(HasHiddenItems());
        public IReadOnlyList<string> RuleSorts => SortNames;
        public IReadOnlyList<string> RuleConditions => ValueRuleMode ? ValueConditions : DateRule ? ComparisonNames : LabelConditions;
        public ImmutableArray<string> RuleMeasures => _ruleMeasures;
        public ImmutableArray<string> RuleScopeNames => _ruleScopeNames;
        public string RulePlaceholder => ValueRuleMode ? "输入汇总值或数量" : DateRule ? "YYYY-MM-DD" : "输入项目标签";
        public string RuleEndPlaceholder => LabelRuleMode && DateRule ? "YYYY-MM-DD" : "输入上限";
        public string RuleStart { get => _ruleStart; set => Set(ref _ruleStart, value); }
        public string RuleEnd { get => _ruleEnd; set => Set(ref _ruleEnd, value); }
        public bool WholeDayRule { get => _wholeDayRule; set => Set(ref _wholeDayRule, value); }

        public int RuleSortIndex
        {
            get => _sortIndex;
            set
            {
                if (_readRule || (uint)value >= SortNames.Length || !Set(ref _sortIndex, value)) return;
                if (value >= 3) ReadRuleScopes();
                Notify(nameof(RuleScopeVisibility)); Notify(nameof(RuleMeasureVisibility));
                SetAxisRule.Requery();
            }
        }

        public int RuleMeasureIndex
        {
            get => _ruleMeasureIndex;
            set { if (!_readRule && (uint)value < (uint)_ruleMeasures.Length && Set(ref _ruleMeasureIndex, value)) SetAxisRule.Requery(); }
        }

        public int RuleScopeIndex
        {
            get => _ruleScopeIndex;
            set { if (!_readRule && (uint)value < (uint)_ruleScopes.Length) Set(ref _ruleScopeIndex, value); }
        }

        public int RuleConditionIndex
        {
            get => _conditionIndex;
            set
            {
                if (_readRule || (uint)value >= (uint)RuleConditions.Count || !Set(ref _conditionIndex, value)) return;
                Notify(nameof(RuleInputVisibility)); Notify(nameof(RuleUpperVisibility)); Notify(nameof(WholeDaysVisibility));
                SetAxisRule.Requery();
            }
        }

        private bool DateRule => _isDateRule;
        private bool HasHiddenItems() => _axisOptions?.HiddenMembers.Any(item => item.Field == _ruleField) == true;
        private bool CanSetRule() => _ruleField >= 0 && (RuleMeasureVisibility != Visibility.Visible ||
            ValueRuleMode && RuleConditionIndex == 0 || (uint)_ruleMeasureIndex < (uint)_ruleMeasures.Length);

        private void ResetAxisDraft(WorkbookPivotDefinition? definition)
        {
            _axisOptions = definition?.AxisOptions;
            ResetMissingItems(definition?.MissingItemsLimit);
            _rulesLayout = _fieldLayout;
            _ruleField = -1;
            AxisRulesOpen = false;
        }

        private void RetainAxisDraft()
        {
            if (!ReferenceEquals(_rulesLayout, _fieldLayout) && _axisOptions is not null && _fieldCache is { } cache && _loadedSource is { } source)
            {
                var before = new WorkbookPivotDefinition(_draftId, Name, source, default,
                    _rulesLayout.Rows, _rulesLayout.Columns, _rulesLayout.Values) { AxisOptions = _axisOptions };
                _axisOptions = WorkbookPivots.RetainAxisOptions(before,
                    before with { RowFields = _fieldLayout.Rows, ColumnFields = _fieldLayout.Columns, Measures = _fieldLayout.Values }, cache);
            }
            _rulesLayout = _fieldLayout;
        }

        private void SyncAxisRules()
        {
            int selected = -1;
            if (FieldSelection is { Area: PivotFieldArea.Source or PivotFieldArea.Row or PivotFieldArea.Column } location && HasField(location))
            {
                int field = _fieldLayout.FieldAt(location);
                if (_fieldLayout.Rows.Contains(field) || _fieldLayout.Columns.Contains(field)) selected = field;
            }
            var captions = _fieldCache is { } cache
                ? _fieldLayout.Values.Select(value => WorkbookPivots.Caption(value, cache.Fields)).ToImmutableArray() : [];
            bool measuresChanged = !_ruleMeasures.SequenceEqual(captions);
            if (measuresChanged) Set(ref _ruleMeasures, captions, nameof(RuleMeasures));
            if (selected != _ruleField || measuresChanged)
            {
                _ruleField = selected;
                if (selected < 0) AxisRulesOpen = false;
                if (!HasRuleMeasures && ValueRuleMode) _ruleMode = 0;
                ReadAxisRule();
            }
            Notify(nameof(RuleContext)); Notify(nameof(AxisRuleContextVisibility)); Notify(nameof(AxisRuleCardVisibility));
            Notify(nameof(HasRuleMeasures)); Notify(nameof(RestoreItemsVisibility)); Notify(nameof(ShowItemsWithoutData));
            AxisRules.Requery(); SetAxisRule.Requery(); RestorePivotItems.Requery();
        }

        private void ToggleAxisRules()
        {
            AxisRulesOpen = !AxisRulesOpen;
            if (!AxisRulesOpen) return;
            DateOptionsOpen = CalculationOpen = ReportOptionsOpen = false;
            ReadAxisRule();
            _owner.RevealPivotAxisRules();
        }

        private void SelectAxisRuleMode(object? parameter)
        {
            if (parameter is not string text || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int mode) ||
                mode < 0 || mode > 2 || mode == 2 && !HasRuleMeasures || mode == _ruleMode) return;
            _ruleMode = mode;
            ReadAxisRule();
            _owner.RevealPivotAxisRules();
        }

        private void ReadAxisRule()
        {
            _readRule = true;
            try
            {
                var sort = _axisOptions?.Sorts.FirstOrDefault(item => item.Field == _ruleField);
                var label = _axisOptions?.LabelFilters.FirstOrDefault(item => item.Field == _ruleField);
                var date = _axisOptions?.DateFilters.FirstOrDefault(item => item.Field == _ruleField);
                var value = _axisOptions?.ValueFilters.FirstOrDefault(item => item.Field == _ruleField);
                _isDateRule = _ruleField >= 0 && label is null && _fieldCache is { } cache &&
                    cache.DateFields.Contains(_ruleField) && !cache.GroupedMembers.ContainsKey(_ruleField);

                Notify(nameof(SortRuleMode)); Notify(nameof(LabelRuleMode)); Notify(nameof(ValueRuleMode));
                Notify(nameof(LabelRuleTitle)); Notify(nameof(RuleConditions));
                Notify(nameof(RulePlaceholder)); Notify(nameof(RuleEndPlaceholder));
                Set(ref _sortIndex, sort is null ? 0 : (int)sort.Direction + (sort.Measure is null ? 1 : 3), nameof(RuleSortIndex));
                string? measure = ValueRuleMode ? value?.Measure : sort?.Measure;
                int measureIndex = measure is null ? -1 : _ruleMeasures.IndexOf(measure, 0, _ruleMeasures.Length, StringComparer.OrdinalIgnoreCase);
                if (!Set(ref _ruleMeasureIndex, measureIndex >= 0 ? measureIndex : _ruleMeasures.IsEmpty ? -1 : 0, nameof(RuleMeasureIndex)))
                    Notify(nameof(RuleMeasureIndex));
                var op = ValueRuleMode ? value?.Operator : DateRule ? date?.Operator : label?.Operator;
                if (!Set(ref _conditionIndex, op is not { } selected ? 0 :
                    (int)selected + 1 - (selected >= Operator.TopCount ? 6 : 0), nameof(RuleConditionIndex)))
                    Notify(nameof(RuleConditionIndex));
                RuleStart = ValueRuleMode ? NumberText(value?.Value) : DateRule ? BoundText(date?.Value) : label?.Value ?? "";
                RuleEnd = ValueRuleMode ? NumberText(value?.Upper) : DateRule ? BoundText(date?.Upper) : label?.Upper ?? "";
                WholeDayRule = date?.WholeDays ?? true;
                if (AxisRulesOpen && SortRuleMode && RuleSortIndex >= 3) ReadRuleScopes();
                Notify(nameof(SortRuleVisibility)); Notify(nameof(FilterRuleVisibility));
                Notify(nameof(RuleMeasureVisibility)); Notify(nameof(RuleScopeVisibility));
                Notify(nameof(RuleInputVisibility)); Notify(nameof(RuleUpperVisibility)); Notify(nameof(WholeDaysVisibility));
                SetAxisRule.Requery();
            }
            finally { _readRule = false; }
        }

        private void ReadRuleScopes()
        {
            var keys = ImmutableArray.CreateBuilder<ImmutableArray<FormulaValue>>();
            keys.Add([]);
            var existing = _axisOptions?.Sorts.FirstOrDefault(item => item.Field == _ruleField)?.OppositeAxisPath ?? [];
            if (_cache is { } cache && !_fieldLayout.Values.IsEmpty)
            {
                try
                {
                    var state = WorkbookPivots.PreviewState(Draft(), cache, _current);
                    var groups = _fieldLayout.Rows.Contains(_ruleField) ? state.ColumnGroups : state.RowGroups;
                    keys.AddRange(groups.Select(group => group.Key).Where(key => !key.IsEmpty));
                }
                catch (WorksheetPivotException) { }
            }
            int selected = keys.ToImmutable().IndexOf(existing, 0, keys.Count, SortMembers);
            if (selected < 0) { selected = keys.Count; keys.Add(existing); }
            _ruleScopes = keys.ToImmutable();
            Set(ref _ruleScopeNames, ["整行或整列汇总", .. _ruleScopes.Skip(1).Select(key => string.Join(" / ", key.Select(Display)))],
                nameof(RuleScopeNames));
            if (!Set(ref _ruleScopeIndex, selected, nameof(RuleScopeIndex))) Notify(nameof(RuleScopeIndex));
        }

        private void ApplyAxisRule()
        {
            if (!CanSetRule()) return;
            try
            {
                var options = _axisOptions ?? new WorkbookPivotAxisOptions();
                if (SortRuleMode)
                {
                    WorkbookPivotSort? sort = RuleSortIndex == 0 ? null : new(_ruleField, RuleSortIndex is 1 or 3
                        ? WorkbookPivotSortDirection.Ascending : WorkbookPivotSortDirection.Descending)
                    {
                        Measure = RuleSortIndex >= 3 ? _ruleMeasures[RuleMeasureIndex] : null,
                        OppositeAxisPath = RuleSortIndex >= 3 ? _ruleScopes[RuleScopeIndex] : []
                    };
                    options = options with { Sorts = ReplaceRule(options.Sorts, rule => rule.Field, sort) };
                }
                else
                {
                    Operator op = (Operator)(RuleConditionIndex - 1 + (ValueRuleMode && RuleConditionIndex >= 9 ? 6 : 0));
                    bool set = RuleConditionIndex != 0, interval = set && WorkbookPivots.IsRangeOperator(op);
                    if (ValueRuleMode)
                    {
                        WorkbookPivotValueFilter? value = set ? new(_ruleField, _ruleMeasures[RuleMeasureIndex], op,
                            RuleNumber(RuleStart), interval ? RuleNumber(RuleEnd) : null) : null;
                        options = options with { ValueFilters = ReplaceRule(options.ValueFilters, rule => rule.Field, value) };
                    }
                    else if (DateRule)
                    {
                        WorkbookPivotDateFilter? date = set ? new(_ruleField, op, RuleDate(RuleStart), interval ? RuleDate(RuleEnd) : null)
                            { WholeDays = WholeDayRule } : null;
                        options = options with { DateFilters = ReplaceRule(options.DateFilters, rule => rule.Field, date) };
                    }
                    else
                    {
                        WorkbookPivotLabelFilter? label = set ? new(_ruleField, op, RuleStart, interval ? RuleEnd : null) : null;
                        options = options with { LabelFilters = ReplaceRule(options.LabelFilters, rule => rule.Field, label) };
                    }
                }
                PublishAxisDraft(options, "已设置规则。可预览后应用透视表。");
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }

        private void RestoreAxisItems()
        {
            if (_axisOptions is not { } options) return;
            try
            {
                PublishAxisDraft(options with { HiddenMembers = [.. options.HiddenMembers.Where(item => item.Field != _ruleField)] },
                    "已恢复隐藏项目。应用透视表以更新工作表。");
            }
            catch (WorksheetPivotException error) { Status = error.Message; }
        }

        private void PublishAxisDraft(WorkbookPivotAxisOptions options, string notice)
        {
            if (_cache is { } cache && !_fieldLayout.Values.IsEmpty)
                _ = WorkbookPivots.Preview(Draft() with { AxisOptions = options }, cache, _current);
            _axisOptions = options.IsEmpty ? null : options;
            PublishFieldLayout(FieldSelection);
            Status = notice;
        }

        private ImmutableArray<T> ReplaceRule<T>(ImmutableArray<T> values, Func<T, int> field, T? item) where T : class
        {
            for (int index = 0; index < values.Length; index++)
                if (field(values[index]) == _ruleField)
                    return item is null ? values.RemoveAt(index) : values.SetItem(index, item);
            return item is null ? values : values.Add(item);
        }

        private string? AxisTileDetail(int index)
        {
            if (_axisOptions is not { } options) return null;
            string? sort = options.Sorts.FirstOrDefault(item => item.Field == index)?.Direction switch
            {
                WorkbookPivotSortDirection.Ascending => "升序", WorkbookPivotSortDirection.Descending => "降序", _ => null
            };
            bool filter = options.LabelFilters.Any(item => item.Field == index) || options.DateFilters.Any(item => item.Field == index) ||
                options.ValueFilters.Any(item => item.Field == index) || options.HiddenMembers.Any(item => item.Field == index);
            return filter ? sort is null ? "筛选" : sort + " · 筛选" : sort;
        }

        private static string NumberText(double? number) => number?.ToString("G17", CultureInfo.CurrentCulture) ?? "";

        private static double RuleNumber(string text)
        {
            if ((double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
                 double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && double.IsFinite(value)) return value;
            throw new WorksheetPivotException("请输入有效的数字。");
        }

        private static DateTime RuleDate(string text) => ParseBound(text) ?? throw new WorksheetPivotException("请输入日期或时间。");
    }
}
