using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class SparklineTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private WorksheetSparklineGroup? _group;
        private Guid _sheetId, _sourceSheetId;
        private CellAddress? _member;
        private ImmutableArray<string> _sheets = [];
        private string _source = "", _destination = "", _minimum = "", _maximum = "", _status = "";
        private bool _open, _regular = true, _axis, _hidden, _rtl;
        private int _kind, _blank, _minMode, _maxMode;
        private WorksheetSparklinePoints _points;

        internal SparklineTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane, () => owner.ActiveSheet is not null);
            New = new(NewGroup, () => CanWrite);
            UseSource = new(() => UseSelection(source: true), () => CanEditRanges);
            UseDestination = new(() => UseSelection(source: false), () => CanEditRanges);
            Apply = new(Save, () => CanWrite);
            DeleteMember = new(() => Remove(_member), () => CanWrite && _member.HasValue);
            DeleteGroup = new(() => Remove(null), () => CanWrite && _group is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand New { get; }
        public WorksCommand UseSource { get; }
        public WorksCommand UseDestination { get; }
        public WorksCommand Apply { get; }
        public WorksCommand DeleteMember { get; }
        public WorksCommand DeleteGroup { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility Existing => UiState.Visible(_group is not null);
        public Visibility CustomMin => UiState.Visible(_minMode == (int)WorksheetSparklineAxisMode.Custom);
        public Visibility CustomMax => UiState.Visible(_maxMode == (int)WorksheetSparklineAxisMode.Custom);
        public Visibility ScaleVisibility => UiState.Visible(_kind != (int)WorksheetSparklineKind.WinLoss);
        public Visibility MarkerVisibility => UiState.Visible(_kind == (int)WorksheetSparklineKind.Line);
        public bool CanWrite => _owner.CanEdit && _owner.ActiveSheet is { Protection: null };
        public bool CanEditRanges => CanWrite && _regular;
        public string Caption => _group is null ? "新建迷你图组" : $"已选迷你图组 · {_group.Members.Length:N0} 格";
        public string RangeHint => _regular ? "目标纵排时每行一图，横排时每列一图。" : "此组使用离散引用。可调整样式或删除单个目标格。";
        public string MemberCaption => _member is { } address ? $"当前目标 {address}" : "在网格选择一个组内目标格";
        public ImmutableArray<string> SourceSheets => _sheets;
        public int SourceSheet
        {
            get => _owner._workbook?.Sheets.Select(sheet => sheet.Id).ToImmutableArray().IndexOf(_sourceSheetId) ?? -1;
            set
            {
                if (_owner._workbook?.Sheets is { } sheets && value >= 0 && value < sheets.Length && _sourceSheetId != sheets[value].Id)
                {
                    _sourceSheetId = sheets[value].Id;
                    Notify(nameof(SourceSheet));
                }
            }
        }
        public string Source { get => _source; set => Set(ref _source, value); }
        public string Destination { get => _destination; set => Set(ref _destination, value); }
        public string Minimum { get => _minimum; set => Set(ref _minimum, value); }
        public string Maximum { get => _maximum; set => Set(ref _maximum, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public bool Axis { get => _axis; set => Set(ref _axis, value); }
        public bool Hidden { get => _hidden; set => Set(ref _hidden, value); }
        public bool RightToLeft { get => _rtl; set => Set(ref _rtl, value); }
        public int Kind
        {
            get => _kind;
            set
            {
                if (value is < 0 or > 2 || !Set(ref _kind, value)) return;
                Notify(nameof(ScaleVisibility)); Notify(nameof(MarkerVisibility));
            }
        }
        public int Blanks { get => _blank; set { if (value is >= 0 and <= 2) Set(ref _blank, value); } }
        public int MinimumMode
        {
            get => _minMode;
            set { if (value is >= 0 and <= 2 && Set(ref _minMode, value)) Notify(nameof(CustomMin)); }
        }
        public int MaximumMode
        {
            get => _maxMode;
            set { if (value is >= 0 and <= 2 && Set(ref _maxMode, value)) Notify(nameof(CustomMax)); }
        }
        public bool Markers { get => PointEnabled(WorksheetSparklinePoints.Markers); set => Point(WorksheetSparklinePoints.Markers, value); }
        public bool Negative { get => PointEnabled(WorksheetSparklinePoints.Negative); set => Point(WorksheetSparklinePoints.Negative, value); }
        public bool First { get => PointEnabled(WorksheetSparklinePoints.First); set => Point(WorksheetSparklinePoints.First, value); }
        public bool Last { get => PointEnabled(WorksheetSparklinePoints.Last); set => Point(WorksheetSparklinePoints.Last, value); }
        public bool High { get => PointEnabled(WorksheetSparklinePoints.High); set => Point(WorksheetSparklinePoints.High, value); }
        public bool Low { get => PointEnabled(WorksheetSparklinePoints.Low); set => Point(WorksheetSparklinePoints.Low, value); }

        internal void Close() => IsOpen = false;

        internal void Refresh()
        {
            var sheets = _owner._workbook?.Sheets.Select(sheet => sheet.Name).ToImmutableArray() ?? [];
            if (!_sheets.SequenceEqual(sheets))
            {
                _sheets = sheets;
                Notify(nameof(SourceSheets)); Notify(nameof(SourceSheet));
            }
            Notify(nameof(CanWrite)); Notify(nameof(CanEditRanges));
            Requery();
        }

        internal void Sync(Worksheet sheet, CellAddress address, CellRange selection)
        {
            if (!IsOpen) return;
            var selected = sheet.SparklineGroups.FirstOrDefault(group => group.Members.Any(member => member.Destination == address));
            var current = selected ?? sheet.SparklineGroups.FirstOrDefault(group => group.Id == _group?.Id);
            if (_sheetId != sheet.Id || !ReferenceEquals(current, _group))
                Load(sheet, current, address, selection);
            else
            {
                _member = selected is not null ? address : null;
                Notify(nameof(MemberCaption)); Requery();
            }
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
            tools.CloseAnnotations(); tools.Audit.Close(); tools.Outline.Close(); tools.GoalSeek.Close(); tools.ArrayFormulas.Close();
            tools.Protection.Close();
            IsOpen = true;
            var group = sheet.SparklineGroups.FirstOrDefault(item => item.Members.Any(member => member.Destination == grid.Anchor));
            Load(sheet, group, grid.Anchor, grid.Selection);
            Refresh();
        }

        private void NewGroup()
        {
            if (_owner.ActiveSheet is { } sheet && _owner._grid is { } grid)
                Load(sheet, null, grid.Anchor, grid.Selection);
        }

        private void Load(Worksheet sheet, WorksheetSparklineGroup? group, CellAddress address, CellRange selection)
        {
            _sheetId = sheet.Id;
            _group = group;
            _member = group?.Members.Any(member => member.Destination == address) == true ? address : null;
            _regular = group is null;
            if (group is null)
            {
                _sourceSheetId = sheet.Id;
                Source = selection.ToString();
                Destination = address.ToString();
            }
            else
            {
                var first = group.Members[0];
                _sourceSheetId = first.SourceSheetId;
                var target = new CellRange(new(group.Members.Min(item => item.Destination.Row), group.Members.Min(item => item.Destination.Column)),
                    new(group.Members.Max(item => item.Destination.Row), group.Members.Max(item => item.Destination.Column)));
                var data = new CellRange(new(group.Members.Min(item => item.Source.Top), group.Members.Min(item => item.Source.Left)),
                    new(group.Members.Max(item => item.Source.Bottom), group.Members.Max(item => item.Source.Right)));
                _regular = TryMembers(_sourceSheetId, data, target, out var expected) && expected.ToHashSet().SetEquals(group.Members);
                Source = _regular ? data.ToString() : "多个独立区域";
                Destination = _regular ? target.ToString() : string.Join(", ", group.Members.Take(5).Select(item => item.Destination));
            }
            Kind = (int)(group?.Kind ?? WorksheetSparklineKind.Line);
            Blanks = (int)(group?.Blanks ?? WorksheetSparklineBlanks.Gap);
            MinimumMode = (int)(group?.Minimum.Mode ?? WorksheetSparklineAxisMode.Individual);
            MaximumMode = (int)(group?.Maximum.Mode ?? WorksheetSparklineAxisMode.Individual);
            Minimum = group?.Minimum.Value?.ToString("G", CultureInfo.CurrentCulture) ?? "";
            Maximum = group?.Maximum.Value?.ToString("G", CultureInfo.CurrentCulture) ?? "";
            Axis = group?.ShowAxis == true; Hidden = group?.IncludeHidden == true; RightToLeft = group?.RightToLeft == true;
            _points = group?.Points ?? WorksheetSparklinePoints.None;
            Notify(nameof(Markers)); Notify(nameof(Negative)); Notify(nameof(First)); Notify(nameof(Last)); Notify(nameof(High)); Notify(nameof(Low));
            Notify(nameof(SourceSheet)); Notify(nameof(Existing)); Notify(nameof(Caption)); Notify(nameof(RangeHint)); Notify(nameof(MemberCaption));
            Notify(nameof(CanEditRanges));
            Status = "";
            Requery();
        }

        private void UseSelection(bool source)
        {
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            if (source)
            {
                _sourceSheetId = sheet.Id;
                Notify(nameof(SourceSheet));
                Source = grid.Selection.ToString();
            }
            else Destination = grid.Selection.ToString();
        }

        private void Save()
        {
            if (_owner.ActiveSheet is not { } sheet || !CanWrite) return;
            _owner.CommitPendingInput();
            ImmutableArray<WorksheetSparkline> members = _group?.Members ?? [];
            if (_regular && (!TryRange(Source, out var source) || !TryRange(Destination, out var destination) ||
                !TryMembers(_sourceSheetId, source, destination, out members)))
            {
                Status = "请填写连续的 Excel 地址。单个目标格对应一行或一列数据，多格目标须与数据行数或列数相同。";
                return;
            }
            if (!TryAxis(MinimumMode, Minimum, out var minimum) || !TryAxis(MaximumMode, Maximum, out var maximum) ||
                minimum.Value is { } low && maximum.Value is { } high && low >= high)
            {
                Status = "请输入有效的自定义上下限。下限必须小于上限。";
                return;
            }
            var group = (_group ?? new(Guid.NewGuid(), WorksheetSparklineKind.Line, members)) with
            {
                Kind = (WorksheetSparklineKind)Kind, Members = members, Blanks = (WorksheetSparklineBlanks)Blanks,
                Points = _points, Minimum = minimum, Maximum = maximum, ShowAxis = Axis, IncludeHidden = Hidden, RightToLeft = RightToLeft
            };
            if (!_owner.Execute(new SetWorksheetSparklineGroup(sheet.Id, group))) return;
            var anchor = _member is { } prior && members.Any(member => member.Destination == prior) ? prior : members[0].Destination;
            _owner._grid?.Select(anchor, anchor, scroll: true);
            if (_owner.ActiveSheet is { } updated)
                Load(updated, updated.SparklineGroups.First(item => item.Id == group.Id), anchor, new CellRange(anchor, anchor));
            Status = $"已保存 {members.Length:N0} 格迷你图。";
        }

        private void Remove(CellAddress? destination)
        {
            if (_group is not { } group || _owner.ActiveSheet is not { } sheet) return;
            _owner.CommitPendingInput();
            if (_owner.Execute(new DeleteWorksheetSparklines(sheet.Id, group.Id, destination)))
                Status = destination is { } address ? $"已删除 {address} 的迷你图。" : "已删除整组迷你图。";
        }

        private bool PointEnabled(WorksheetSparklinePoints value) => _points.HasFlag(value);
        private void Point(WorksheetSparklinePoints value, bool enabled, [System.Runtime.CompilerServices.CallerMemberName] string property = "")
        {
            var next = enabled ? _points | value : _points & ~value;
            if (next == _points) return;
            _points = next;
            Notify(property);
        }

        private void Requery()
        {
            Toggle.Requery(); New.Requery(); UseSource.Requery(); UseDestination.Requery(); Apply.Requery();
            DeleteMember.Requery(); DeleteGroup.Requery();
        }

        private static bool TryAxis(int mode, string text, out WorksheetSparklineAxis axis)
        {
            axis = new((WorksheetSparklineAxisMode)mode);
            if (axis.Mode != WorksheetSparklineAxisMode.Custom) return true;
            if ((!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) &&
                !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) || !double.IsFinite(value)) return false;
            axis = axis with { Value = value };
            return true;
        }

        private static bool TryRange(string text, out CellRange range)
        {
            range = default;
            var parts = text.Split(':', 2);
            if (!CellAddress.TryParse(parts[0], out var first)) return false;
            var last = first;
            if (parts.Length > 1 && !CellAddress.TryParse(parts[1], out last)) return false;
            range = new(new(Math.Min(first.Row, last.Row), Math.Min(first.Column, last.Column)),
                new(Math.Max(first.Row, last.Row), Math.Max(first.Column, last.Column)));
            return true;
        }

        private static bool TryMembers(Guid sheet, CellRange source, CellRange target, out ImmutableArray<WorksheetSparkline> members)
        {
            members = [];
            if (sheet == Guid.Empty || target.Count > 2_000) return false;
            if (target.Count == 1)
            {
                if (source.Top != source.Bottom && source.Left != source.Right) return false;
                members = [new(target.Start, sheet, source)];
                return true;
            }
            if (target.Left == target.Right && target.Bottom - target.Top == source.Bottom - source.Top)
                members = [.. Enumerable.Range(0, (int)target.Count).Select(offset => new WorksheetSparkline(new(target.Top + offset, target.Left), sheet,
                    new(new(source.Top + offset, source.Left), new(source.Top + offset, source.Right))))];
            else if (target.Top == target.Bottom && target.Right - target.Left == source.Right - source.Left)
                members = [.. Enumerable.Range(0, (int)target.Count).Select(offset => new WorksheetSparkline(new(target.Top, target.Left + offset), sheet,
                    new(new(source.Top, source.Left + offset), new(source.Bottom, source.Left + offset))))];
            return !members.IsEmpty;
        }
    }
}
