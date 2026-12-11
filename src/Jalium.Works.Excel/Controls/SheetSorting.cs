using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class SortTools : Bindable, IDisposable
    {
        private readonly ExcelEditor _owner;
        private readonly LatestUiRequest _preflight = new();
        private bool _open, _busy, _header, _matchCase, _checkQueued, _disposed;
        private int _orientation, _textOrder = (int)WorksheetSortTextOrder.Regional;
        private string _range = "", _culture = "", _scope = "";
        private string _resultStatus = "", _capabilityStatus = "", _selectionIssue = "", _rangeIssue = "";
        private SortContext? _fieldsContext, _resultContext;
        private WorksheetSortPreflight? _approval;
        private SortFieldChoice[] _fields = [];
        private CellRange? _data;
        private bool _fixedOrientation;

        internal SortTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() => IsOpen = !IsOpen, () => IsOpen || !_busy && !_disposed && owner.ActiveTab is not null);
            UseSelection = new(() => LoadSelection(loadSaved: false), () => owner._grid is not null && !_busy);
            Add = new(AddKey, () => Keys.Count < SortRows.MaximumKeys && Fields.Length > 0 && !_busy);
            Apply = new(() => _ = ApplyAsync(), CanApply);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Add { get; }
        public WorksCommand Apply { get; }
        public ObservableCollection<SortKeyRow> Keys { get; } = [];
        public SortFieldChoice[] Fields => _fields;
        public string Scope { get => _scope; private set { if (Set(ref _scope, value)) Notify(nameof(ScopeVisibility)); } }
        public string Status => _resultStatus.Length != 0 ? _resultStatus : _capabilityStatus;
        public bool CanChangeOrientation => !_fixedOrientation && !_busy;
        public bool CanEditSettings => !_busy;
        public string HeaderLabel => ByColumn ? "首列是标题" : "首行是标题";
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility ScopeVisibility => UiState.Visible(Scope.Length > 0);
        public Visibility CultureVisibility => UiState.Visible(TextOrderIndex == (int)WorksheetSortTextOrder.Regional);
        private bool ByColumn => OrientationIndex == (int)WorksheetSortOrientation.Columns;

        public bool IsOpen
        {
            get => _open;
            set
            {
                if (!Set(ref _open, value)) return;
                Notify(nameof(Visibility));
                if (value)
                {
                    var tools = _owner._tools;
                    tools.Names.Close();
                    tools.Validation.Close();
                    tools.Conditions.Close();
                    tools.Filters.Close();
                    tools.Tables.Close();
                    tools.Pivots.Close();
                    tools.Print.Close();
                    tools.Cleanup.Close();
                    tools.Charts.Close();
                    tools.Sparklines.Close();
                    tools.CloseAnnotations();
                    tools.Audit.Close();
                    tools.Outline.Close();
                    tools.GoalSeek.Close();
                    tools.ArrayFormulas.Close();
                    LoadSelection(loadSaved: true);
                }
                else
                {
                    _preflight.Cancel();
                    _approval = null;
                    _fieldsContext = null;
                    _selectionIssue = "";
                    SetResult("");
                    SetCapability("");
                    foreach (var key in Keys) key.Stop();
                }
                Requery();
            }
        }

        public string Range
        {
            get => _range;
            set
            {
                if (Set(ref _range, value))
                {
                    RefreshFieldsForDraft();
                }
            }
        }

        public int OrientationIndex
        {
            get => _orientation;
            set
            {
                if (value is < 0 or > 1 || !CanChangeOrientation || !Set(ref _orientation, value)) return;
                Notify(nameof(HeaderLabel));
                RefreshFieldsForDraft();
            }
        }

        public bool Header
        {
            get => _header;
            set { if (Set(ref _header, value)) RefreshFieldsForDraft(); }
        }

        public int TextOrderIndex
        {
            get => _textOrder;
            set
            {
                if (value is < 0 or > 3 || !Set(ref _textOrder, value)) return;
                Notify(nameof(CultureVisibility));
                DraftChanged();
            }
        }

        public bool MatchCase { get => _matchCase; set { if (Set(ref _matchCase, value)) DraftChanged(); } }
        public string CultureName { get => _culture; set { if (Set(ref _culture, value)) DraftChanged(); } }

        private void LoadSelection(bool loadSaved)
        {
            if (loadSaved)
            {
                foreach (var key in Keys) key.Stop();
                Keys.Clear();
                Set(ref _range, "", nameof(Range));
            }
            SetResult("");
            if (!_owner.TryCommitPendingInput())
            {
                _selectionIssue = "请先完成当前单元格输入。";
                RefreshFields(CurrentContext());
                return;
            }
            if (CurrentContext() is not { Sheet.IsChartSheet: false } context || _owner._grid is not { } grid)
            {
                RefreshFields(CurrentContext());
                return;
            }
            if (!_owner.RequireSingleArea())
            {
                _selectionIssue = "请选择一个连续区域，或直接输入排序区域。";
                RefreshFields(context);
                return;
            }
            _selectionIssue = "";
            var sheet = context.Sheet;
            var selection = grid.Selection;
            var table = sheet.Tables.FirstOrDefault(item => Contains(item.Range, selection));
            var filter = sheet.AutoFilter?.Range ?? (sheet.AdvancedFilter is { IsActive: true } advanced ? advanced.Source : (CellRange?)null);
            if (filter is { } available && !Contains(available, selection)) filter = null;
            var area = table?.FilterRange ?? filter ?? ExpandSelection(sheet, selection);
            var saved = loadSaved ? table?.SortState : null;
            if (loadSaved && table is null && sheet.SortState is { } candidate && MatchesSaved(candidate, selection, area))
                saved = candidate;
            bool header = table is not null || filter is not null || saved is null && LooksLikeHeader(sheet, area);
            if (saved is not null && table is null && filter is null) area = saved.Range;

            if (!loadSaved)
            {
                Set(ref _header, header, nameof(Header));
                Set(ref _range, area.ToString(), nameof(Range));
                RefreshFields(context);
                return;
            }

            Set(ref _orientation, (int)(saved?.Options.Orientation ?? WorksheetSortOrientation.Rows), nameof(OrientationIndex));
            Set(ref _header, header, nameof(Header));
            Set(ref _range, area.ToString(), nameof(Range));
            Notify(nameof(HeaderLabel));
            Set(ref _matchCase, saved?.Options.MatchCase ?? false, nameof(MatchCase));
            Set(ref _culture, saved?.Options.CultureName ?? CultureInfo.CurrentCulture.Name, nameof(CultureName));
            if (Set(ref _textOrder, (int)(saved?.Options.TextOrder ?? WorksheetSortTextOrder.Regional), nameof(TextOrderIndex)))
                Notify(nameof(CultureVisibility));
            RefreshFields(context);
            if (saved is not null)
                foreach (var key in saved.Keys) Keys.Add(new SortKeyRow(this, key));
            else
                Keys.Add(new SortKeyRow(this, new(ByColumn ? grid.Anchor.Row : grid.Anchor.Column)));
            RefreshKeys();

            static bool Contains(CellRange outer, CellRange inner) => outer.Contains(inner.Start) && outer.Contains(inner.End);
            static bool MatchesSaved(WorksheetSortState saved, CellRange selected, CellRange expanded)
            {
                var data = saved.Range;
                if (data == expanded || selected.Count == 1 && data.Contains(selected.Start)) return true;
                return saved.Options.Orientation == WorksheetSortOrientation.Rows
                    ? data.Left == expanded.Left && data.Right == expanded.Right && data.Top == expanded.Top + 1 && data.Bottom == expanded.Bottom
                    : data.Top == expanded.Top && data.Bottom == expanded.Bottom && data.Left == expanded.Left + 1 && data.Right == expanded.Right;
            }
        }

        private static CellRange ExpandSelection(Worksheet sheet, CellRange selection)
        {
            if (selection.Left != selection.Right || selection.Count > SortRows.MaximumCells) return selection;
            int top = selection.Top, bottom = selection.Bottom, left = selection.Left, right = selection.Right;
            bool oneCell = selection.Count == 1;
            bool changed;
            do
            {
                changed = false;
                if (left > 0 && HasColumn(left - 1)) { left--; changed = true; }
                if (right < CellAddress.ColumnCount - 1 && HasColumn(right + 1)) { right++; changed = true; }
                if (oneCell && top > 0 && HasRow(top - 1)) { top--; changed = true; }
                if (oneCell && bottom < CellAddress.RowCount - 1 && HasRow(bottom + 1)) { bottom++; changed = true; }
            } while (changed && (long)(bottom - top + 1) * (right - left + 1) <= SortRows.MaximumCells);
            return new(new(top, left), new(bottom, right));

            bool HasColumn(int column)
            {
                for (int row = top; row <= bottom; row++)
                    if (sheet.Cells.GetValueOrDefault(new(row, column)) is { Input.Length: > 0 }) return true;
                return false;
            }

            bool HasRow(int row)
            {
                for (int column = left; column <= right; column++)
                    if (sheet.Cells.GetValueOrDefault(new(row, column)) is { Input.Length: > 0 }) return true;
                return false;
            }
        }

        private static bool LooksLikeHeader(Worksheet sheet, CellRange area)
        {
            if (area.Top == area.Bottom) return false;
            bool separated = false;
            for (int column = area.Left; column <= area.Right; column++)
            {
                var heading = sheet.Cells.GetValueOrDefault(new(area.Top, column));
                var next = sheet.Cells.GetValueOrDefault(new(area.Top + 1, column));
                if (heading is not { IsFormula: false, Input.Length: > 0 } || FormulaValue.FromCell(heading).Kind != FormulaValueKind.Text)
                    return false;
                separated |= next is { IsFormula: true } || next is not null &&
                    (FormulaValue.FromCell(next).Kind is FormulaValueKind.Number or FormulaValueKind.Boolean ||
                     heading.Style is { Bold: true } && next.Style is not { Bold: true });
            }
            return separated;
        }

        private SortContext? CurrentContext()
        {
            if (_owner.Session is not { } session || session.Snapshot is not { Document: WorkbookDocument book } snapshot ||
                book.Sheets.FirstOrDefault(sheet => sheet.Id == _owner._selectedSheet && sheet.IsVisible) is not { } sheet)
                return null;
            return new(session, snapshot, book, sheet, _owner.HasSheetGroup);
        }

        private static bool TryRange(SortContext context, string text, out CellRange range)
        {
            range = default;
            if (!WorksheetRangeAddress.TryParse(context.Book, context.Sheet.Id, text, out var address) ||
                address.SheetId != context.Sheet.Id) return false;
            range = address.Range;
            return true;
        }

        private void RefreshFieldsForDraft()
        {
            _selectionIssue = "";
            SetResult("");
            RefreshFields(CurrentContext());
        }

        private void RefreshFields(SortContext? context)
        {
            _fieldsContext = context;
            _data = null;
            _fixedOrientation = false;
            _rangeIssue = "";
            Scope = "";
            SortFieldChoice[] fields = [];
            if (context is { Sheet.IsChartSheet: false } current && TryRange(current, Range, out var area))
            {
                var sheet = current.Sheet;
                var table = sheet.Tables.FirstOrDefault(item => item.Range.Intersects(area));
                var filter = sheet.AutoFilter?.Range ?? (sheet.AdvancedFilter is { IsActive: true } advanced ? advanced.Source : (CellRange?)null);
                _fixedOrientation = table is not null || filter is { } active && active.Intersects(area);
                if (_fixedOrientation && ByColumn)
                {
                    Set(ref _orientation, (int)WorksheetSortOrientation.Rows, nameof(OrientationIndex));
                    Notify(nameof(HeaderLabel));
                }
                Scope = table?.Name ?? "";
                var shape = new SortRows(sheet.Id, area, [], Header && !ByColumn)
                {
                    Options = new(Orientation: (WorksheetSortOrientation)OrientationIndex), FirstColumnIsHeader = Header && ByColumn
                };
                if (area.Count > SortRows.MaximumCells)
                    _rangeIssue = $"一次排序最多可选 {SortRows.MaximumCells:N0} 个单元格。";
                else if (shape.DataRange() is { } data)
                {
                    _data = data;
                    int start = ByColumn ? area.Top : area.Left, end = ByColumn ? area.Bottom : area.Right;
                    fields = Enumerable.Range(start, end - start + 1).Select(Field).ToArray();
                    SortFieldChoice Field(int index)
                    {
                        string label = ByColumn ? (index + 1).ToString(CultureInfo.InvariantCulture) : CellAddress.ColumnLabel(index);
                        if (Header)
                        {
                            var cell = sheet.Cells.GetValueOrDefault(ByColumn ? new(index, area.Left) : new(area.Top, index));
                            if (cell is { IsFormula: false, Input.Length: > 0 })
                                label += " · " + cell.Input[..Math.Min(cell.Input.Length, 96)];
                        }
                        return new(index, label);
                    }
                }
                else
                    _rangeIssue = ByColumn ? "标题右侧没有可排序的记录。" : "标题下方没有可排序的记录。";
            }
            else if (Range.Length != 0)
                _rangeIssue = "请输入当前工作表中的有效排序区域。";
            Set(ref _fields, fields, nameof(Fields));
            Notify(nameof(CanChangeOrientation));
            RefreshKeys();
        }

        private void AddKey()
        {
            if (Fields.Length == 0 || Keys.Count >= SortRows.MaximumKeys) return;
            var field = Fields.FirstOrDefault(candidate => Keys.All(key => key.Field != candidate.Index)) ?? Fields[0];
            Keys.Add(new SortKeyRow(this, new(field.Index)));
            DraftChanged();
            RefreshKeys();
        }

        private void RefreshKeys()
        {
            for (int index = 0; index < Keys.Count; index++) Keys[index].Refresh(index);
            Requery();
            ScheduleCheck();
        }

        private void ChangeKeyPosition(SortKeyRow key, int offset)
        {
            int from = Keys.IndexOf(key), to = from + offset;
            if (from < 0 || to < 0 || to >= Keys.Count || _busy) return;
            Keys.Move(from, to);
            DraftChanged();
            RefreshKeys();
        }

        private void RemoveKey(SortKeyRow key)
        {
            if (Keys.Count > 1 && !_busy && Keys.Remove(key))
            {
                key.Stop();
                DraftChanged();
                RefreshKeys();
            }
        }

        private bool CanApply() =>
            IsOpen && !_busy && _approval is { IsReady: true } plan && _fieldsContext is { } context &&
            SameView(context) && context.Session.Snapshot.Revision == plan.Revision;

        private bool SameView(SortContext context) =>
            IsOpen && !_disposed && ReferenceEquals(_owner.Session, context.Session) &&
            _owner._selectedSheet == context.Sheet.Id && _owner.HasSheetGroup == context.Grouped;

        private bool IsCurrent(SortContext context) =>
            SameView(context) && context.Session.Snapshot.Revision == context.Snapshot.Revision;

        private SortRows BuildSort(SortContext context, CellRange range) =>
            new(context.Sheet.Id, range, [.. Keys.Select(key => key.Build())], Header && !ByColumn)
            {
                FirstColumnIsHeader = Header && ByColumn,
                Options = new((WorksheetSortOrientation)OrientationIndex, (WorksheetSortTextOrder)TextOrderIndex,
                    TextOrderIndex == (int)WorksheetSortTextOrder.Regional ? CultureName.Trim() : null, MatchCase)
            };

        private void DraftChanged()
        {
            _selectionIssue = "";
            SetResult("");
            ScheduleCheck();
        }

        private void SetResult(string value, SortContext? context = null)
        {
            _resultContext = context;
            Set(ref _resultStatus, value, nameof(Status));
        }

        private void SetCapability(string value) => Set(ref _capabilityStatus, value, nameof(Status));

        private void ScheduleCheck()
        {
            _approval = null;
            Apply.Requery();
            if (!IsOpen || _busy || _disposed) return;
            _preflight.Cancel();
            SetCapability("");
            if (_checkQueued) return;
            _checkQueued = true;
            _owner.Dispatcher.BeginInvoke(() =>
            {
                _checkQueued = false;
                if (IsOpen && !_busy && !_disposed) _ = CheckAsync();
            });
        }

        private async Task CheckAsync()
        {
            var current = CurrentContext();
            if (current != _fieldsContext)
            {
                RefreshSnapshot();
                return;
            }
            if (current is not { } context) return;
            if (LocalIssue(context) is { } issue)
            {
                SetCapability(issue);
                return;
            }
            if (_data is null || Keys.Count == 0 || Keys.Any(key => !key.Ready) || !TryRange(context, Range, out var range))
                return;

            using var request = _preflight.Begin();
            if (request is null) return;
            var sort = BuildSort(context, range);
            SetCapability("正在检查排序范围…");
            try
            {
                var plan = await ExcelSdk.PreflightSortAsync(context.Session, context.Snapshot, sort, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (!IsCurrent(context)) return;
                    _approval = plan;
                    SetCapability(Describe(plan));
                    Apply.Requery();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (IsCurrent(context)) SetCapability(error.Message);
                }).ConfigureAwait(false);
            }
        }

        private string? LocalIssue(SortContext context)
        {
            if (context.Session.IsReadOnly) return "工作簿以只读方式打开。";
            if (context.Sheet.IsChartSheet) return "图表工作表没有可排序的单元格。";
            if (context.Grouped) return "请先取消工作表编组，再执行排序。";
            if (_selectionIssue.Length != 0) return _selectionIssue;
            return _rangeIssue.Length == 0 ? null : _rangeIssue;
        }

        private static string Describe(WorksheetSortPreflight plan) => plan.Diagnostic?.Message ??
            (plan.Status == WorksheetSortPreflightStatus.NoChanges ? "选区顺序保持不变。" : "");

        private async Task ApplyAsync()
        {
            if (!CanApply() || _approval is not { } approval || _fieldsContext is not { } original ||
                !_owner.RequireSingleWorksheet()) return;
            string rangeText = Range;
            if (!_owner.TryCommitPendingInput())
            {
                SetResult("请先完成当前单元格输入。", CurrentContext());
                return;
            }
            if (!SameView(original) || CurrentContext() is not { } context) return;
            if (!TryRange(context, rangeText, out var range) || range != approval.RequestedRange)
            {
                RefreshFields(context);
                SetResult("排序区域已更新，请检查后重新应用排序。", context);
                return;
            }

            using var request = _preflight.Begin();
            if (request is null) return;
            _busy = true;
            Notify(nameof(CanEditSettings));
            Notify(nameof(CanChangeOrientation));
            Requery();
            SetResult("正在排序…", context);
            try
            {
                if (context.Snapshot.Revision != approval.Revision)
                {
                    approval = await ExcelSdk.PreflightSortAsync(context.Session, context.Snapshot, approval.Sort, request.Token);
                    if (!request.IsCurrent || !SameView(context)) return;
                    if (!approval.IsReady)
                    {
                        SetResult(Describe(approval), context);
                        return;
                    }
                }

                var result = await Task.Run(() => ExcelSdk.ApplySortWithPreflight(context.Session, approval), request.Token);
                if (request.IsCurrent && SameView(context))
                    SetResult(result.Changed ? $"已应用排序 · {range}" : "选区顺序保持不变。", CurrentContext());
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (EditConflictException)
            {
                if (request.IsCurrent && SameView(context)) SetResult("工作表已更新，请重新应用排序。", CurrentContext());
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException)
            {
                if (request.IsCurrent && SameView(context)) SetResult(error.Message, CurrentContext());
            }
            finally
            {
                _busy = false;
                Notify(nameof(CanEditSettings));
                Notify(nameof(CanChangeOrientation));
                RefreshSnapshot();
                ScheduleCheck();
            }
        }

        internal void Requery()
        {
            Toggle.Requery();
            UseSelection.Requery();
            Add.Requery();
            Apply.Requery();
            foreach (var key in Keys) key.Requery();
        }

        internal void RefreshSnapshot()
        {
            var context = IsOpen && !_disposed ? CurrentContext() : null;
            if (IsOpen && !_disposed && context != _fieldsContext)
            {
                if (!_busy && _resultContext != context) SetResult("");
                RefreshFields(context);
            }
            else Requery();
        }

        public void Dispose()
        {
            _disposed = true;
            _preflight.Dispose();
            foreach (var key in Keys) key.Stop();
        }

        private readonly record struct SortContext(DocumentSession Session, DocumentSnapshot Snapshot, WorkbookDocument Book,
            Worksheet Sheet, bool Grouped);

        private async Task RefreshChoicesAsync(SortKeyRow key, LatestUiRequest.Request request, WorksheetFilterVisualKind kind)
        {
            if (_data is not { } data || _fieldsContext is not { } context) return;
            try
            {
                var choices = await ExcelSdk.GetSortVisualsAsync(context.Snapshot, context.Sheet.Id, data, key.Field,
                    (WorksheetSortOrientation)OrientationIndex, kind, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (IsCurrent(context) && _fieldsContext == context) key.SetChoices(choices);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (IsCurrent(context) && _fieldsContext == context) key.VisualStatus = error.Message;
                }).ConfigureAwait(false);
            }
        }

        public sealed record SortFieldChoice(int Index, string Label);

        public sealed class SortKeyRow : Bindable
        {
            private readonly SortTools _tools;
            private readonly LatestUiRequest _requests = new();
            private FilterVisualChoice[] _choices = [];
            private WorksheetFilterCriteria? _selected;
            private (SortContext Context, CellRange Range, int Field, int Mode, int Orientation)? _lastRequest;
            private string _title = "", _custom = "", _visualStatus = "";
            private bool _descending, _textAsNumber;
            private int _index, _field, _mode;

            internal SortKeyRow(SortTools tools, SheetSortKey key)
            {
                _tools = tools;
                _field = key.Column;
                _descending = key.Direction == SortDirection.Descending;
                _selected = key.Appearance;
                _mode = key.Appearance switch
                {
                    WorksheetColorFilter color => color.Target == WorksheetFilterVisualKind.FillColor ? 1 : 2,
                    WorksheetIconFilter => 3,
                    _ => key.CustomList.IsEmpty ? 0 : 4
                };
                _custom = string.Join(Environment.NewLine, key.CustomList);
                _textAsNumber = key.TreatNumericTextAsNumber;
                Up = new(() => tools.ChangeKeyPosition(this, -1), () => _index > 0 && !tools._busy);
                Down = new(() => tools.ChangeKeyPosition(this, 1), () => _index < tools.Keys.Count - 1 && !tools._busy);
                Remove = new(() => tools.RemoveKey(this), () => tools.Keys.Count > 1 && !tools._busy);
                ToggleDirection = new(() =>
                {
                    _descending = !_descending;
                    Notify(nameof(Direction));
                    tools.DraftChanged();
                }, () => !tools._busy);
            }

            public string Title { get => _title; private set => Set(ref _title, value); }
            public SortFieldChoice[] Fields => _tools.Fields;
            internal int Field => _field;
            internal bool Ready => FieldIndex >= 0 && (Mode is not (>= 1 and <= 3) || _selected is not null) &&
                (Mode != 4 || !string.IsNullOrWhiteSpace(CustomList));
            public string Direction => Mode is >= 1 and <= 3
                ? _tools.ByColumn ? _descending ? "靠右" : "靠左" : _descending ? "置底" : "置顶"
                : _descending ? "降序" : "升序";
            public string CustomList { get => _custom; set { if (Set(ref _custom, value)) _tools.DraftChanged(); } }
            public bool TextAsNumber { get => _textAsNumber; set { if (Set(ref _textAsNumber, value)) _tools.DraftChanged(); } }
            public Visibility CustomVisibility => UiState.Visible(Mode == 4);
            public Visibility ValueVisibility => UiState.Visible(Mode == 0);
            public Visibility VisualVisibility => UiState.Visible(Mode is >= 1 and <= 3);
            public WorksCommand Up { get; }
            public WorksCommand Down { get; }
            public WorksCommand Remove { get; }
            public WorksCommand ToggleDirection { get; }
            public FilterVisualChoice[] Choices => _choices;
            public string VisualStatus { get => _visualStatus; internal set => Set(ref _visualStatus, value); }
            public int FieldIndex
            {
                get => Array.FindIndex(Fields, choice => choice.Index == Field);
                set
                {
                    if (value >= 0 && value < Fields.Length && Set(ref _field, Fields[value].Index))
                    {
                        _selected = null;
                        RequestChoices();
                        _tools.DraftChanged();
                    }
                }
            }

            public int Mode
            {
                get => _mode;
                set
                {
                    if (value is < 0 or > 4 || !Set(ref _mode, value)) return;
                    _selected = null;
                    Notify(nameof(Direction));
                    Notify(nameof(CustomVisibility));
                    Notify(nameof(ValueVisibility));
                    Notify(nameof(VisualVisibility));
                    RequestChoices();
                    _tools.DraftChanged();
                }
            }

            public int ChoiceIndex
            {
                get => Array.FindIndex(Choices, choice => choice.Criterion == _selected);
                set
                {
                    if (value >= 0 && value < Choices.Length && _selected != Choices[value].Criterion)
                    {
                        _selected = Choices[value].Criterion;
                        Notify(nameof(ChoiceIndex));
                        _tools.DraftChanged();
                    }
                }
            }

            internal SheetSortKey Build()
            {
                var custom = Mode == 4 ? CustomList.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
                return new(Field, _descending ? SortDirection.Descending : SortDirection.Ascending)
                {
                    Appearance = Mode is >= 1 and <= 3 ? _selected : null, CustomList = [.. custom],
                    TreatNumericTextAsNumber = Mode == 0 && TextAsNumber
                };
            }

            internal void Refresh(int index)
            {
                _index = index;
                Title = index == 0 ? "主要排序键" : $"第 {index + 1} 排序键";
                if (FieldIndex < 0 && Fields.Length > 0)
                {
                    _field = Fields[0].Index;
                    _selected = null;
                }
                Notify(nameof(Fields));
                Notify(nameof(FieldIndex));
                Notify(nameof(Direction));
                RequestChoices();
            }

            internal void Requery()
            {
                Up.Requery();
                Down.Requery();
                Remove.Requery();
                ToggleDirection.Requery();
            }

            internal void Stop()
            {
                _lastRequest = null;
                _requests.Cancel();
            }

            internal void SetChoices(WorksheetFilterVisualOptions options)
            {
                var values = options.Choices.ToList();
                if (_selected is { } saved && !values.Contains(saved)) values.Add(saved);
                bool selectedFirst = _selected is null && values.Count != 0;
                if (selectedFirst) _selected = values[0];
                Set(ref _choices, values.Select(criterion => new FilterVisualChoice(criterion)).ToArray(), nameof(Choices));
                Notify(nameof(ChoiceIndex));
                VisualStatus = !options.IsComplete ? "仅显示部分外观选项。" : values.Count == 0 ? "这个字段没有可用的外观。" : "";
                if (selectedFirst) _tools.ScheduleCheck();
            }

            internal void RequestChoices()
            {
                (SortContext, CellRange, int, int, int)? scope =
                    _tools._fieldsContext is { } context && _tools._data is { } range
                        ? (context, range, Field, Mode, _tools.OrientationIndex) : null;
                if (scope == _lastRequest) return;
                _lastRequest = scope;
                _requests.Cancel();
                Set(ref _choices, [], nameof(Choices));
                Notify(nameof(ChoiceIndex));
                VisualStatus = "";
                if (scope.HasValue && Mode is >= 1 and <= 3 && FieldIndex >= 0) _ = LoadAsync();
            }

            private async Task LoadAsync()
            {
                using var request = _requests.Begin();
                if (request is null) return;
                VisualStatus = "正在读取颜色或图标…";
                await _tools.RefreshChoicesAsync(this, request, (WorksheetFilterVisualKind)(Mode - 1)).ConfigureAwait(false);
            }
        }
    }
}
