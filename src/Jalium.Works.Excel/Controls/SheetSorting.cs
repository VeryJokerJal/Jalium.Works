using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class SortTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private bool _open, _busy, _header, _matchCase;
        private int _orientation, _textOrder = (int)WorksheetSortTextOrder.Regional;
        private string _range = "", _culture = "", _scope = "", _status = "";
        private SortFieldChoice[] _fields = [];
        private CellRange? _data;
        private bool _fixedOrientation;

        internal SortTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() => IsOpen = !IsOpen, () => owner.CanEdit || IsOpen);
            UseSelection = new(() => LoadSelection(loadSaved: false), () => owner._grid is not null && !_busy);
            Add = new(AddKey, () => Keys.Count < SortRows.MaximumKeys && Fields.Length > 0 && !_busy);
            Apply = new(() => _ = ApplyAsync(), () => owner.CanEdit && _data is not null && Keys.Count > 0 &&
                !_busy && Keys.All(key => key.Ready));
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Add { get; }
        public WorksCommand Apply { get; }
        public ObservableCollection<SortKeyRow> Keys { get; } = [];
        public SortFieldChoice[] Fields => _fields;
        public string Scope { get => _scope; private set { if (Set(ref _scope, value)) Notify(nameof(ScopeVisibility)); } }
        public string Status { get => _status; private set => Set(ref _status, value); }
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
                    foreach (var key in Keys) key.Stop();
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
                    Status = "";
                    RefreshFields();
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
                RefreshFields();
            }
        }

        public bool Header
        {
            get => _header;
            set { if (Set(ref _header, value)) RefreshFields(); }
        }

        public int TextOrderIndex
        {
            get => _textOrder;
            set
            {
                if (value is < 0 or > 3 || !Set(ref _textOrder, value)) return;
                Notify(nameof(CultureVisibility));
            }
        }

        public bool MatchCase { get => _matchCase; set => Set(ref _matchCase, value); }
        public string CultureName { get => _culture; set => Set(ref _culture, value); }

        private void LoadSelection(bool loadSaved)
        {
            _owner.CommitPendingInput();
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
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
                Status = "";
                RefreshFields();
                return;
            }

            foreach (var key in Keys) key.Stop();
            Keys.Clear();
            Set(ref _orientation, (int)(saved?.Options.Orientation ?? WorksheetSortOrientation.Rows), nameof(OrientationIndex));
            Set(ref _header, header, nameof(Header));
            Set(ref _range, area.ToString(), nameof(Range));
            Notify(nameof(HeaderLabel));
            MatchCase = saved?.Options.MatchCase ?? false;
            CultureName = saved?.Options.CultureName ?? CultureInfo.CurrentCulture.Name;
            TextOrderIndex = (int)(saved?.Options.TextOrder ?? WorksheetSortTextOrder.Regional);
            Status = "";
            RefreshFields();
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

        private bool TryRange(out CellRange range)
        {
            range = default;
            if (_owner._workbook is not { } book || _owner.ActiveSheet is not { } sheet ||
                !WorksheetRangeAddress.TryParse(book, sheet.Id, Range, out var address) || address.SheetId != sheet.Id)
                return false;
            range = address.Range;
            return true;
        }

        private void RefreshFields()
        {
            _data = null;
            _fixedOrientation = false;
            Scope = "";
            SortFieldChoice[] fields = [];
            bool parsed = TryRange(out var area);
            if (parsed && area.Count > SortRows.MaximumCells)
                Status = $"一次排序最多可选 {SortRows.MaximumCells:N0} 个单元格。";
            else if (parsed && _owner.ActiveSheet is { } sheet)
            {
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
                if (shape.DataRange() is { } data)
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
            }
            Set(ref _fields, fields, nameof(Fields));
            Notify(nameof(CanChangeOrientation));
            RefreshKeys();
        }

        private void AddKey()
        {
            if (Fields.Length == 0 || Keys.Count >= SortRows.MaximumKeys) return;
            var field = Fields.FirstOrDefault(candidate => Keys.All(key => key.Field != candidate.Index)) ?? Fields[0];
            Keys.Add(new SortKeyRow(this, new(field.Index)));
            RefreshKeys();
        }

        private void RefreshKeys()
        {
            for (int index = 0; index < Keys.Count; index++) Keys[index].Refresh(index);
            Requery();
        }

        private void ChangeKeyPosition(SortKeyRow key, int offset)
        {
            int from = Keys.IndexOf(key), to = from + offset;
            if (from < 0 || to < 0 || to >= Keys.Count || _busy) return;
            Keys.Move(from, to);
            RefreshKeys();
        }

        private void RemoveKey(SortKeyRow key)
        {
            if (Keys.Count > 1 && !_busy && Keys.Remove(key))
            {
                key.Stop();
                RefreshKeys();
            }
        }

        private async Task ApplyAsync()
        {
            if (!_owner.RequireSingleWorksheet()) return;
            _owner.CommitPendingInput();
            if (_owner.Session is not { IsReadOnly: false } session || _owner.ActiveSheet is not { } sheet || !TryRange(out var range))
                return;
            var snapshot = session.Snapshot;
            var sort = new SortRows(sheet.Id, range, [.. Keys.Select(key => key.Build())], Header && !ByColumn)
            {
                FirstColumnIsHeader = Header && ByColumn,
                Options = new((WorksheetSortOrientation)OrientationIndex, (WorksheetSortTextOrder)TextOrderIndex,
                    TextOrderIndex == (int)WorksheetSortTextOrder.Regional ? CultureName.Trim() : null, MatchCase)
            };
            if (sort.DataRange() is not { } data || (ByColumn ? data.Left == data.Right : data.Top == data.Bottom))
            {
                Status = ByColumn ? "请选择至少两列数据。" : "请选择至少两行数据。";
                return;
            }
            _busy = true;
            Notify(nameof(CanEditSettings));
            Notify(nameof(CanChangeOrientation));
            Requery();
            Status = "正在排序…";
            try
            {
                var result = await Task.Run(() => session.Execute(new EditCommand(Guid.NewGuid(), snapshot.Document.Id,
                    snapshot.Revision, "local", sort, "Desktop")));
                if (IsOpen && _owner.Session == session && _owner.ActiveSheet?.Id == sheet.Id)
                    Status = result.Changed ? $"已应用排序 · {range}" : "选区顺序保持不变。";
            }
            catch (EditConflictException)
            {
                if (IsOpen && _owner.Session == session) Status = "工作表已更新，请重新应用排序。";
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException)
            {
                if (IsOpen && _owner.Session == session) Status = error.Message;
            }
            finally
            {
                _busy = false;
                Notify(nameof(CanEditSettings));
                Notify(nameof(CanChangeOrientation));
                Requery();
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
            if (IsOpen)
                foreach (var key in Keys) key.RequestChoices();
            Requery();
        }

        private async Task RefreshChoicesAsync(SortKeyRow key, LatestUiRequest.Request request, WorksheetFilterVisualKind kind)
        {
            if (_data is not { } data || _owner.ActiveSheet is not { } sheet || _owner.Session?.Snapshot is not { } snapshot)
                return;
            try
            {
                var choices = await ExcelSdk.GetSortVisualsAsync(snapshot, sheet.Id, data, key.Field,
                    (WorksheetSortOrientation)OrientationIndex, kind, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () => key.SetChoices(choices)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => key.VisualStatus = error.Message).ConfigureAwait(false);
            }
        }

        public sealed record SortFieldChoice(int Index, string Label);

        public sealed class SortKeyRow : Bindable
        {
            private readonly SortTools _tools;
            private readonly LatestUiRequest _requests = new();
            private FilterVisualChoice[] _choices = [];
            private WorksheetFilterCriteria? _selected;
            private (CellRange? Range, int Field, int Mode, int Orientation, long? Revision) _lastRequest;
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
                ToggleDirection = new(() => { _descending = !_descending; Notify(nameof(Direction)); }, () => !tools._busy);
            }

            public string Title { get => _title; private set => Set(ref _title, value); }
            public SortFieldChoice[] Fields => _tools.Fields;
            internal int Field => _field;
            internal bool Ready => FieldIndex >= 0 && (Mode is not (>= 1 and <= 3) || _selected is not null) &&
                (Mode != 4 || !string.IsNullOrWhiteSpace(CustomList));
            public string Direction => Mode is >= 1 and <= 3
                ? _tools.ByColumn ? _descending ? "靠右" : "靠左" : _descending ? "置底" : "置顶"
                : _descending ? "降序" : "升序";
            public string CustomList { get => _custom; set { if (Set(ref _custom, value)) _tools.Apply.Requery(); } }
            public bool TextAsNumber { get => _textAsNumber; set => Set(ref _textAsNumber, value); }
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
                        _tools.Apply.Requery();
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

            internal void Stop() => _requests.Cancel();

            internal void SetChoices(WorksheetFilterVisualOptions options)
            {
                var values = options.Choices.ToList();
                if (_selected is { } saved && !values.Contains(saved)) values.Add(saved);
                _selected ??= values.FirstOrDefault();
                Set(ref _choices, values.Select(criterion => new FilterVisualChoice(criterion)).ToArray(), nameof(Choices));
                Notify(nameof(ChoiceIndex));
                VisualStatus = !options.IsComplete ? "仅显示部分外观选项。" : values.Count == 0 ? "这个字段没有可用的外观。" : "";
                _tools.Apply.Requery();
            }

            internal void RequestChoices()
            {
                var scope = (_tools._data, Field, Mode, _tools.OrientationIndex, _tools._owner.Session?.Snapshot.Revision);
                if (scope == _lastRequest) { _tools.Apply.Requery(); return; }
                _lastRequest = scope;
                Stop();
                Set(ref _choices, [], nameof(Choices));
                Notify(nameof(ChoiceIndex));
                VisualStatus = "";
                _tools.Apply.Requery();
                if (Mode is >= 1 and <= 3 && _tools._data is not null && FieldIndex >= 0) _ = LoadAsync();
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
