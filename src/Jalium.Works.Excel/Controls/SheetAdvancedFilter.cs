using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class AdvancedFilterTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private readonly LatestUiRequest _request = new();
        private Guid _sheet;
        private WorksheetAdvancedFilterPreview? _preview;
        private ApplyWorksheetAdvancedFilter? _command;
        private bool _open, _unique, _overwrite, _busy;
        private int _mode;
        private string _source = "", _criteria = "", _destination = "", _summary = "", _detail = "", _status = "";

        public AdvancedFilterTools(ExcelEditor owner, Action toggle)
        {
            _owner = owner;
            Toggle = new(toggle, () => _owner.ActiveSheet is not null);
            UseSelection = new(ReadSelection, () => _owner._grid is not null && !_busy);
            Preview = new(() => _ = BuildPreviewAsync(), () => IsOpen && !_busy);
            Apply = new(ApplyPreview, () => !_busy && _owner.CanEdit && _preview is { } preview && (preview.OccupiedCells == 0 || Overwrite));
            Clear = new(ClearFilter, () => !_busy && _owner.CanEdit && Active);
            Reapply = new(ReapplyFilter, () => !_busy && _owner.CanEdit && Active);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UseSelection { get; }
        public WorksCommand Preview { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Clear { get; }
        public WorksCommand Reapply { get; }
        internal bool IsOpen
        {
            get => _open;
            private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); }
        }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool Active => _owner.ActiveSheet?.AdvancedFilter is { IsActive: true };
        public Visibility ActiveVisibility => UiState.Visible(Active);
        public Visibility DestinationVisibility => UiState.Visible(Mode == 1);
        public Visibility OverwriteVisibility => UiState.Visible(_preview is { OccupiedCells: > 0 });
        public Visibility ResultVisibility => UiState.Visible(Summary.Length != 0);
        public string Source { get => _source; set { if (Set(ref _source, value)) ResetPreview(); } }
        public string Criteria { get => _criteria; set { if (Set(ref _criteria, value)) ResetPreview(); } }
        public string Destination { get => _destination; set { if (Set(ref _destination, value)) ResetPreview(); } }
        public bool Unique { get => _unique; set { if (Set(ref _unique, value)) ResetPreview(); } }
        public string Summary { get => _summary; private set { if (Set(ref _summary, value)) Notify(nameof(ResultVisibility)); } }
        public string Detail { get => _detail; private set => Set(ref _detail, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public bool Overwrite
        {
            get => _overwrite;
            set { if (Set(ref _overwrite, value)) Apply.Requery(); }
        }
        public int Mode
        {
            get => _mode;
            set
            {
                if (value is < 0 or > 1 || !Set(ref _mode, value)) return;
                Notify(nameof(DestinationVisibility));
                ResetPreview();
            }
        }
        public string ApplyText => Mode == 0 ? "应用筛选" : "提取记录";

        internal void Open()
        {
            IsOpen = true;
            _sheet = Guid.Empty;
            Refresh();
        }

        internal void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            ResetPreview();
            Requery();
        }

        internal void Dispose() => _request.Dispose();

        internal void Refresh()
        {
            if (IsOpen && _owner.ActiveSheet is { } sheet)
            {
                if (_sheet != sheet.Id)
                {
                    _sheet = sheet.Id;
                    var saved = sheet.AdvancedFilter;
                    if (saved is not null) Source = saved.Source.ToString();
                    else ReadSelection();
                    Criteria = saved?.Criteria is { } criteria ? Reference(criteria) : "";
                    Destination = saved?.ExtractHeaders is { } extract ? Reference(extract) : "";
                    Unique = saved?.UniqueOnly == true;
                    Mode = saved is { IsActive: false, ExtractHeaders: not null } ? 1 : 0;
                    ResetPreview();
                    if (saved is { IsActive: true })
                        Summary = $"已应用 · {saved.Source.Bottom - saved.Source.Top - saved.FilteredRows.Length:N0} 行匹配";
                }
                else if (_preview is { } pending && pending.Revision != _owner.Session?.Snapshot.Revision)
                    ResetPreview();
            }
            Requery();
        }

        private void ReadSelection()
        {
            if (_owner._grid is not { } grid || _owner.ActiveSheet is not { } sheet) return;
            var range = grid.Selection;
            if (range.Count == 1 && sheet.Tables.FirstOrDefault(table => table.Range.Contains(range.Start)) is { } table)
                range = table.FilterRange;
            Source = range.ToString();
        }

        private async Task BuildPreviewAsync()
        {
            _owner.CommitPendingInput();
            ResetPreview();
            var snapshot = _owner.Session?.Snapshot;
            if (snapshot?.Document is not WorkbookDocument workbook || _owner.ActiveSheet is not { } sheet) return;
            var command = ReadCommand(workbook, sheet.Id);
            if (command is null) return;
            using var request = _request.Begin();
            if (request is null) return;
            SetBusy(true);
            Status = "正在计算匹配记录…";
            try
            {
                var preview = await ExcelSdk.PreviewAdvancedFilterAsync(snapshot, command, request.Token);
                if (!request.Token.IsCancellationRequested && IsOpen && _owner.Session?.Snapshot == snapshot && _sheet == sheet.Id)
                {
                    _preview = preview;
                    _command = command;
                    string rows = preview.MatchingRows.Length == 0 ? "" : "匹配行 " +
                        string.Join("、", preview.MatchingRows.Take(8).Select(row => row + 1)) + (preview.MatchingRows.Length > 8 ? "…" : "");
                    Summary = $"{preview.MatchingRows.Length:N0} / {preview.DataRows:N0} 行匹配";
                    Detail = preview.Output is { } output ? "提取区域 " + Reference(output) : rows;
                    Status = preview.OccupiedCells > 0 ? $"{preview.OccupiedCells:N0} 个已有单元格将被替换或清除。" : "";
                    Notify(nameof(OverwriteVisibility));
                }
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException)
            {
                if (!request.Token.IsCancellationRequested) Status = error.Message;
            }
            finally
            {
                SetBusy(false);
            }
        }

        private ApplyWorksheetAdvancedFilter? ReadCommand(WorkbookDocument workbook, Guid sheet)
        {
            if (!WorksheetRangeAddress.TryParse(workbook, sheet, Source, out var data) || data.SheetId != sheet || data.Range.Top == data.Range.Bottom)
            {
                Status = "请选择当前工作表内带标题和数据的区域。";
                return null;
            }
            WorksheetRangeAddress? criteria = null, output = null;
            if (!string.IsNullOrWhiteSpace(Criteria))
            {
                if (!WorksheetRangeAddress.TryParse(workbook, sheet, Criteria, out var parsed) || parsed.Range.Top == parsed.Range.Bottom)
                {
                    Status = "请输入带标题和条件的区域，例如 F1:H3。";
                    return null;
                }
                criteria = parsed;
            }
            if (Mode == 1)
            {
                if (!WorksheetRangeAddress.TryParse(workbook, sheet, Destination, out var parsed) || parsed.Range.Top != parsed.Range.Bottom)
                {
                    Status = "请输入一个空起点或单行标题区域。";
                    return null;
                }
                output = parsed;
            }
            return new(sheet, data.Range, criteria, output, Unique);
        }

        private void ApplyPreview()
        {
            if (!_owner.RequireSingleWorksheet()) return;
            if (_preview is not { } preview || _command is not { } command) return;
            _ = ExecuteAsync(command with { AllowOverwrite = Overwrite }, preview.Revision, preview.Output is not null ? "已提取记录。" : "已应用高级筛选。");
        }

        private void ClearFilter()
        {
            if (_owner.ActiveSheet is { } sheet && _owner.Session is { } session)
                _ = ExecuteAsync(new ClearWorksheetAdvancedFilter(sheet.Id), session.Snapshot.Revision, "已清除高级筛选。");
        }

        private void ReapplyFilter()
        {
            if (_owner.ActiveSheet is not { AdvancedFilter: { IsActive: true } saved } sheet || _owner.Session is not { } session) return;
            if (!WorksheetAdvancedFilters.CanReapply(saved))
            {
                Status = "源文件只保存了筛选结果。请选择条件区域或仅保留唯一记录，然后预览。";
                return;
            }
            _ = ExecuteAsync(new ApplyWorksheetAdvancedFilter(sheet.Id, saved.Source, saved.Criteria, UniqueOnly: saved.UniqueOnly),
                session.Snapshot.Revision, "已重新应用高级筛选。");
        }

        private async Task ExecuteAsync(DocumentEdit edit, long revision, string success)
        {
            _owner.CommitPendingInput();
            if (_owner.Session is not { IsReadOnly: false } session) return;
            Guid sheet = _sheet;
            var outputSummary = _preview?.Output is null ? "" : Summary;
            var outputDetail = _preview?.Output is null ? "" : Detail;
            SetBusy(true);
            try
            {
                var document = session.Snapshot.Document.Id;
                await Task.Run(() => session.Execute(new EditCommand(Guid.NewGuid(), document, revision, "local", edit, "Desktop")));
                if (!IsOpen || _owner.Session != session || _sheet != sheet) return;
                ResetPreview();
                if (outputSummary.Length != 0)
                {
                    Summary = outputSummary;
                    Detail = outputDetail;
                }
                else if (_owner.ActiveSheet?.AdvancedFilter is { IsActive: true } applied)
                    Summary = $"已应用 · {applied.Source.Bottom - applied.Source.Top - applied.FilteredRows.Length:N0} 行匹配";
                Status = success;
            }
            catch (EditConflictException)
            {
                ResetPreview();
                if (IsOpen && _owner.Session == session && _sheet == sheet) Status = "工作表已更新，请重新预览。";
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or InvalidDataException)
            {
                if (IsOpen && _owner.Session == session && _sheet == sheet) Status = error.Message;
            }
            finally
            {
                SetBusy(false);
            }
        }

        private string Reference(WorksheetRangeAddress address)
        {
            if (address.SheetId == _sheet) return address.Range.ToString();
            var title = _owner._workbook?.Sheets.FirstOrDefault(sheet => sheet.Id == address.SheetId)?.Name ?? "";
            return "'" + title.Replace("'", "''", StringComparison.Ordinal) + "'!" + address.Range;
        }

        private void ResetPreview()
        {
            _request.Cancel();
            _preview = null;
            _command = null;
            Overwrite = false;
            Summary = Detail = Status = "";
            Notify(nameof(ApplyText));
            Notify(nameof(OverwriteVisibility));
            Apply.Requery();
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            Requery();
        }

        private void Requery()
        {
            Notify(nameof(Active));
            Notify(nameof(ActiveVisibility));
            Toggle.Requery(); UseSelection.Requery(); Preview.Requery(); Apply.Requery(); Clear.Requery(); Reapply.Requery();
        }
    }
}
