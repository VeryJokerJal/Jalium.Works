using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class ManagementTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private ImmutableArray<ManagedSheetRow> _rows = [];
        private ManagedSheetRow? _selected;
        private ExcelWorksheetCopyPreview? _preview;
        private Guid _activeId, _copySource, _copyId;
        private long _previewRevision = -1;
        private bool _open, _refreshing;
        private string _name = "", _copyName = "", _status = "";

        internal ManagementTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePanel, () => owner._workbook is not null);
            Rename = new(() => Edit(new RenameWorksheet(Selected!.Id, Name.Trim())), () => CanManage &&
                WorksheetManagement.ValidName(Name.Trim()) && Name.Trim() != Selected!.Name);
            Remove = new(() => Edit(new DeleteWorksheet(Selected!.Id)), () => CanManage && CanHideOrRemove);
            ChangeVisibility = new(SetVisibility, () => CanManage && (!Selected!.IsVisible || CanHideOrRemove));
            MoveEarlier = new(() => Move(-1), () => CanManage && RowIndex > 0);
            MoveLater = new(() => Move(1), () => CanManage && RowIndex >= 0 && RowIndex + 1 < Rows.Length);
            AssignColor = new(value => { if (value is SheetColorChoice color) Edit(new SetWorksheetTabColor(Selected!.Id, color.Hex)); },
                value => CanManage && value is SheetColorChoice color && Selected!.Color != color.Hex);
            ClearColor = new(() => Edit(new SetWorksheetTabColor(Selected!.Id, null)), () => CanManage && Selected?.Color is not null);
            PreviewCopy = new(BeginCopy, () => CanManage && owner._workbook?.Sheets.Length < WorksheetManagement.MaximumSheets);
            ApplyCopy = new(ConfirmCopy, () => owner.CanEditStructure && _preview is not null);
            CancelCopy = new(EndCopy);
            Colors = [
                new("松绿", "#3C815E", AssignColor), new("靛蓝", "#5071C8", AssignColor), new("紫藤", "#7761B2", AssignColor),
                new("琥珀", "#B7772F", AssignColor), new("玫瑰", "#A45E73", AssignColor), new("石青", "#5B7182", AssignColor)
            ];
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Rename { get; }
        public WorksCommand Remove { get; }
        public WorksCommand ChangeVisibility { get; }
        public WorksCommand MoveEarlier { get; }
        public WorksCommand MoveLater { get; }
        public WorksCommand AssignColor { get; }
        public WorksCommand ClearColor { get; }
        public WorksCommand PreviewCopy { get; }
        public WorksCommand ApplyCopy { get; }
        public WorksCommand CancelCopy { get; }
        public IReadOnlyList<SheetColorChoice> Colors { get; }
        public bool IsOpen => _open;
        public bool IsReadOnly => !CanManage;
        public string Count => $"{Rows.Length} 张工作表";
        public ImmutableArray<ManagedSheetRow> Rows => _rows;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility ListVisibility => UiState.Visible(_copyId == Guid.Empty);
        public Visibility CopyVisibility => UiState.Visible(_copyId != Guid.Empty);
        public string VisibilityAction => Selected?.IsVisible == false ? "恢复显示" : "隐藏";
        public string CopyPosition => _preview is { } plan ? $"“{plan.Result.Name}”将位于第 {plan.Result.Position + 1} 位" : "";
        public string NativeDrawings => _preview?.Result.NativeDrawingCount is > 0 and var count
            ? $"原生绘图 {count} 个，保留其原始数据和关联。" : "";
        public Visibility NativeDrawingsVisibility => UiState.Visible(NativeDrawings.Length > 0);
        public ImmutableArray<SheetCopyNameRow> NameChanges { get; private set; } = [];
        public string Status
        {
            get => _status;
            private set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); }
        }
        public Visibility StatusVisibility => UiState.Visible(Status.Length > 0);
        public string Name { get => _name; set { if (Set(ref _name, value ?? "")) Rename.Requery(); } }
        public string CopyName
        {
            get => _copyName;
            set
            {
                if (Set(ref _copyName, value ?? "") && _owner.Session is { } session)
                    UpdatePreview(session.Snapshot);
            }
        }

        public ManagedSheetRow? Selected
        {
            get => _selected;
            set
            {
                if (value is null && _refreshing || !Set(ref _selected, value)) return;
                Name = value?.Name ?? "";
                if (!_refreshing && value is { IsVisible: true }) _owner.SelectSheet(value.Id);
                UpdateCommands();
            }
        }

        private bool CanManage => _owner.CanEditStructure && Selected is not null && _copyId == Guid.Empty;
        private bool CanHideOrRemove => _owner._workbook is { Sheets.Length: > 1 } book &&
            (Selected?.IsVisible == false || book.Sheets.Count(sheet => sheet.IsVisible) > 1);
        private int RowIndex => Selected is { } row ? Rows.IndexOf(row) : -1;

        internal void Close()
        {
            if (!_open) return;
            _open = false;
            EndCopy();
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
        }

        internal void Refresh(ImmutableArray<Worksheet> sheets, Guid active)
        {
            Toggle.Requery();
            if (!_open) return;
            var rows = sheets.Where(sheet => sheet.Visibility != WorksheetVisibility.VeryHidden)
                .Select(sheet => new ManagedSheetRow(sheet.Id, sheet.Name, sheet.IsVisible, sheet.TabColor, sheet.IsChartSheet)).ToImmutableArray();
            Guid preferred = _activeId == active && Selected is { } selected ? selected.Id : active;
            _activeId = active;
            _refreshing = true;
            try
            {
                if (!rows.SequenceEqual(_rows))
                {
                    _rows = rows;
                    Notify(nameof(Rows));
                    Notify(nameof(Count));
                }
                Selected = _rows.FirstOrDefault(row => row.Id == preferred) ?? _rows.FirstOrDefault(row => row.Id == active);
            }
            finally { _refreshing = false; }
            if (_copyId != Guid.Empty && _owner.Session is { } session && session.Snapshot.Revision != _previewRevision)
                UpdatePreview(session.Snapshot);
            UpdateCommands();
        }

        private void TogglePanel()
        {
            if (_open) { Close(); _owner.Activate(); return; }
            if (_owner._workbook is not { } book) return;
            _owner._tools.Search.Close(restoreFocus: false);
            _open = true;
            _activeId = Guid.Empty;
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            Refresh(book.Sheets, _owner._selectedSheet);
        }

        private void UpdateCommands()
        {
            Rename.Requery();
            Remove.Requery();
            ChangeVisibility.Requery();
            MoveEarlier.Requery();
            MoveLater.Requery();
            AssignColor.Requery();
            ClearColor.Requery();
            PreviewCopy.Requery();
            ApplyCopy.Requery();
            Notify(nameof(IsReadOnly));
            Notify(nameof(VisibilityAction));
        }

        private bool Edit(DocumentEdit command) => _owner.TryCommitPendingInput() && _owner.Execute(command);

        private void SetVisibility()
        {
            if (Selected is not { } row) return;
            var visibility = row.IsVisible ? WorksheetVisibility.Hidden : WorksheetVisibility.Visible;
            if (Edit(new SetWorksheetVisibility(row.Id, visibility)) && visibility == WorksheetVisibility.Visible)
                _owner.SelectSheet(row.Id);
        }

        private void Move(int direction)
        {
            if (_owner._workbook is not { } book || Selected is not { } row) return;
            int below = RowIndex + direction;
            if (below < 0 || below >= Rows.Length) return;
            int index = WorksheetManagement.Index(book, Rows[below].Id);
            if (direction > 0) index++;
            Edit(new MoveWorksheet(row.Id, index < book.Sheets.Length ? book.Sheets[index].Id : null));
        }

        private void BeginCopy()
        {
            if (Selected is not { } sheet || !_owner.TryCommitPendingInput() || _owner.Session is not { } session) return;
            _copySource = sheet.Id;
            _copyId = Guid.NewGuid();
            _copyName = "";
            UpdatePreview(session.Snapshot);
            _copyName = _preview?.Result.Name ?? "";
            Notify(nameof(CopyName));
            Notify(nameof(ListVisibility));
            Notify(nameof(CopyVisibility));
            UpdateCommands();
        }

        private void UpdatePreview(DocumentSnapshot snapshot)
        {
            if (_copyId == Guid.Empty) return;
            string requested = CopyName.Trim();
            _previewRevision = snapshot.Revision;
            try
            {
                _preview = ExcelSdk.PrepareWorksheetCopy(snapshot, new(_copySource, _copyId, requested.Length == 0 ? null : requested));
                NameChanges = [.. _preview.Result.NameChanges.Select(change => new SheetCopyNameRow(change))];
                Status = "";
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
            {
                _preview = null;
                NameChanges = [];
                Status = error.Message;
            }
            Notify(nameof(NameChanges));
            Notify(nameof(CopyPosition));
            Notify(nameof(NativeDrawings));
            Notify(nameof(NativeDrawingsVisibility));
            ApplyCopy.Requery();
        }

        private void ConfirmCopy()
        {
            if (_preview is not { } plan || _owner.Session is not { } session || !_owner.TryCommitPendingInput()) return;
            var snapshot = session.Snapshot;
            if (snapshot.Document.Id != plan.DocumentId || snapshot.Revision != plan.Revision)
            {
                UpdatePreview(snapshot);
                Status = "工作簿已更新，请核对当前复制预览。";
                return;
            }
            try
            {
                if (!session.Execute(EditCommand.Create(snapshot, plan.Command, "Desktop")).Changed) return;
                EndCopy();
                _owner.SelectSheet(plan.Result.SheetId);
                _owner.SetStatus($"已复制工作表 {plan.Result.Name}");
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
            {
                Status = error.Message;
            }
        }

        private void EndCopy()
        {
            _copyId = _copySource = Guid.Empty;
            _preview = null;
            Status = "";
            Notify(nameof(ListVisibility));
            Notify(nameof(CopyVisibility));
            UpdateCommands();
        }
    }

    private sealed record ManagedSheetRow(Guid Id, string Name, bool IsVisible, string? Color, bool IsChartSheet)
    {
        public Brush? Swatch => Color is { } rgb ? UiState.Brush(rgb) : null;
        public Visibility HiddenVisibility => UiState.Visible(!IsVisible);
        public Visibility ChartIconVisibility => UiState.Visible(IsChartSheet);
        public string AccessibleLabel => Name + (IsChartSheet ? "，图表工作表" : "") + (IsVisible ? "" : "，已隐藏");
    }

    private sealed record SheetColorChoice(string Name, string Hex, WorksCommand Command)
    {
        public Brush Swatch => UiState.Brush(Hex);
        public string Label => Name + "标签颜色";
    }

    private sealed class SheetCopyNameRow(WorksheetCopyNameChange change)
    {
        public string Kind => change.Kind switch
        {
            WorksheetCopyNameKind.Worksheet => "工作表",
            WorksheetCopyNameKind.Table => "表格",
            WorksheetCopyNameKind.PivotTable => "数据透视表",
            WorksheetCopyNameKind.DataConnection => "数据连接",
            _ => "名称作用域"
        };
        public string Label => change.Kind == WorksheetCopyNameKind.DefinedNameScope
            ? change.Original + " · 副本局部名称" : $"{change.Original}  →  {change.Copy}";
    }
}
