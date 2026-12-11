using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private const string CutMarkerFormat = "Jalium Works Worksheet Cut 2";
    private static readonly Guid CutProcess = Guid.NewGuid();
    private static CutTicket? _clipboardCut;

    private void Cut(object? sender, EventArgs e)
    {
        if (!CanPasteCells || !RequireSingleWorksheet() || !RequireSingleArea() || _grid is not { } grid || Session is not { } session) return;
        try
        {
            if (!TryCommitPendingInput() || ActiveSheet is not { } sheet || _calculation is not { } calculation) return;
            if (sheet.Protection is not null) throw new SpreadsheetProtectionException("取消工作表保护后才能剪切单元格。", sheet.Id);
            var selection = grid.Selection;
            var packet = ExcelSdk.CopyCells(sheet, selection, calculation, visibleOnly: !SelectsWholeTable(sheet, selection));
            if (packet.Rows.Length != selection.Bottom - selection.Top + 1 || packet.Columns.Length != selection.Right - selection.Left + 1)
                throw new InvalidOperationException("剪切需要连续的可见区域。请调整选区，或取消隐藏的行列。");
            var snapshot = session.Snapshot;
            var ticket = new CutTicket(Guid.NewGuid(), new(this), new(session), snapshot.Revision, sheet.Id, selection);
            CopyToSystemClipboard(packet, sheet, calculation, ticket.Token);
            var previous = Interlocked.Exchange(ref _clipboardCut, ticket);
            previous?.RefreshOwner();
            _tools.PasteSpecial.Close();
            RefreshCutOutline(snapshot);
            SetStatus($"已剪切 {selection} · 选择目标后粘贴");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
    }

    private bool CancelCut(bool announce = false, bool anyOwner = false)
    {
        var cut = Volatile.Read(ref _clipboardCut);
        if (cut is null || !anyOwner && (!cut.Owner.TryGetTarget(out var owner) || !ReferenceEquals(owner, this)) ||
            !ClearCut(cut)) return false;
        if (announce) SetStatus("已取消剪切");
        return true;
    }

    private static bool ClearCut(CutTicket cut)
    {
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _clipboardCut, null, cut), cut)) return false;
        cut.RefreshOwner();
        return true;
    }

    private void RefreshCutOutline(DocumentSnapshot? snapshot)
    {
        CellRange? range = Volatile.Read(ref _clipboardCut) is { } pending && snapshot is not null &&
            pending.Owner.TryGetTarget(out var owner) && ReferenceEquals(owner, this) &&
            snapshot.Revision == pending.Revision && ActiveSheet?.Id == pending.SourceSheetId ? pending.Source : null;
        foreach (var pane in _panes)
            if (pane.Visible) pane.Grid.ShowCutRange(range);
    }

    private static byte[] WriteCutMarker(Guid token)
    {
        var bytes = new byte[32];
        CutProcess.TryWriteBytes(bytes);
        token.TryWriteBytes(bytes.AsSpan(16));
        return bytes;
    }

    private static Guid? ReadCutMarker(IDataObject clipboard) => clipboard.GetDataPresent(CutMarkerFormat, autoConvert: false) &&
        clipboard.GetData(CutMarkerFormat, autoConvert: false) is byte[] { Length: >= 32 } bytes &&
        bytes.AsSpan(32).IndexOfAnyExcept((byte)0) < 0 && new Guid(bytes.AsSpan(0, 16)) == CutProcess
            ? new Guid(bytes.AsSpan(16, 16)) : null;

    private async Task<bool> TryPasteCutAsync(IDataObject clipboard, CellGrid grid, Worksheet target, DocumentSession session)
    {
        var marker = ReadCutMarker(clipboard);
        if (marker is null) { CancelCut(anyOwner: true); return false; }
        if (!RequireSingleWorksheet()) return true;
        if (Volatile.Read(ref _clipboardCut) is not { } cut || cut.Token != marker)
        {
            SetStatus("此剪切区域已移动或失效。请重新剪切。");
            return true;
        }
        if (!cut.SourceSession.TryGetTarget(out var source) || source.Snapshot.Revision != cut.Revision)
        {
            ClearCut(cut);
            throw new EditConflictException("剪切后来源工作簿已关闭或更改。请重新选择来源并剪切。");
        }

        var snapshot = session.Snapshot;
        var destination = grid.Anchor;
        if (ReferenceEquals(source, session))
            await MoveGridRangeAsync(grid, session, snapshot, new(cut.SourceSheetId, cut.Source, target.Id, destination, cut.Token), cut);
        else
            await MoveBetweenWorkbooksAsync(grid, source, session, snapshot, new(cut.SourceSheetId, cut.Source, target.Id, destination, cut.Token), cut);
        return true;
    }

    private async Task MoveBetweenWorkbooksAsync(CellGrid grid, DocumentSession source, DocumentSession destination,
        DocumentSnapshot snapshot, MoveWorkbookRange move, CutTicket cut)
    {
        var preview = move.Preview(source, destination, cut.Revision, snapshot.Revision);
        if (preview.RequiresConfirmation)
        {
            string name = destination.Path is { } path ? Path.GetFileName(path) : destination.DisplayName ?? "目标工作簿";
            string sheet = ((WorkbookDocument)snapshot.Document).Sheets.First(item => item.Id == move.DestinationSheetId).Name;
            if (!await ConfirmMoveAsync(preview, $"「{name}」中的「{sheet}」")) return;
            move = move with { AllowOverwrite = true };
        }
        EnsureCutDestination(cut, destination, grid, move.DestinationSheetId, move.Destination);
        move.Apply(source, destination, cut.Revision, snapshot.Revision);
        ClearCut(cut);
        SelectEditedRange(grid, preview.Destination, "已从另一工作簿移动");
    }

    private void EnsureCutDestination(CutTicket cut, DocumentSession session, CellGrid grid, Guid sheet, CellAddress address)
    {
        if (!ReferenceEquals(Session, session) || !ReferenceEquals(_grid, grid) || ActiveSheet?.Id != sheet || grid.Anchor != address ||
            !ReferenceEquals(Volatile.Read(ref _clipboardCut), cut) || Clipboard.GetDataObject() is not { } data || ReadCutMarker(data) != cut.Token)
            throw new EditConflictException("移动目标或剪切来源已更改。请重新选择后重试。");
    }

    private async void GridRangeDragged(CellRangeDrag drag)
    {
        if (!CanPasteCells || Session is not { } session || _grid is not { } grid || ActiveSheet is not { } sheet) return;
        var snapshot = session.Snapshot;
        try
        {
            if (drag.Fill)
            {
                FillGridRange(grid, sheet, drag.Source, drag.Destination, drag.Copy ? WorksheetFillMode.CopyCells : WorksheetFillMode.Automatic, visibleOnly: true);
                return;
            }
            if (!RequireSingleWorksheet()) return;
            if (_calculation is not { } calculation) return;
            var anchor = new CellAddress(drag.Destination.Top, drag.Destination.Left);
            if (drag.Copy)
            {
                var copied = ExcelSdk.CopyCells(sheet, drag.Source, calculation);
                var preview = ExcelSdk.PreviewPasteCells(snapshot, sheet.Id, anchor, copied, default);
                SubmitValidatedInput(preview.Edit, () => SelectEditedRange(grid, preview.Range, "已复制"), snapshot);
                return;
            }
            if (!SelectsWholeTable(sheet, drag.Source))
            {
                var visibility = ExcelSdk.ProjectVisibleSelection(calculation, sheet.Id, drag.Source);
                if (visibility.Rows.Length != drag.Source.Bottom - drag.Source.Top + 1 || visibility.Columns.Length != drag.Source.Right - drag.Source.Left + 1)
                    throw new InvalidOperationException("拖动移动需要连续的可见来源单元格。");
            }
            await MoveGridRangeAsync(grid, session, snapshot, new(sheet.Id, drag.Source, sheet.Id, anchor, Guid.NewGuid()));
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
    }

    private static bool SelectsWholeTable(Worksheet sheet, CellRange selection)
        => sheet.Tables.Any(table => selection.Top == table.Range.Top && selection.Bottom == table.Range.Bottom &&
            selection.Left == table.Range.Left && selection.Right == table.Range.Right);

    private async Task MoveGridRangeAsync(CellGrid grid, DocumentSession session, DocumentSnapshot snapshot,
        MoveWorksheetRange move, CutTicket? cut = null)
    {
        if (snapshot.Document is not WorkbookDocument book) return;
        if (move.SourceSheetId == move.DestinationSheetId && move.Source.Top == move.Destination.Row && move.Source.Left == move.Destination.Column)
        {
            if (cut is not null) ClearCut(cut);
            return;
        }
        var preview = move.Preview(book);
        if (preview.RequiresConfirmation)
        {
            string target = book.Sheets.First(sheet => sheet.Id == move.DestinationSheetId).Name;
            if (!await ConfirmMoveAsync(preview, $"「{target}」")) return;
            if (cut is not null) EnsureCutDestination(cut, session, grid, move.DestinationSheetId, move.Destination);
            else if (!ReferenceEquals(Session, session) || !ReferenceEquals(_grid, grid) || ActiveSheet?.Id != move.DestinationSheetId)
                throw new EditConflictException("移动目标已更改。请重新选择后重试。");
            move = move with { AllowOverwrite = true };
        }
        SubmitValidatedInput(move, () =>
        {
            if (cut is not null) ClearCut(cut);
            SelectEditedRange(grid, preview.Destination, "已移动");
        }, snapshot);
    }

    private async Task<bool> ConfirmMoveAsync(WorksheetRangeMovePreview preview, string target)
    {
        _reviewingClipboard = true;
        try
        {
            var choice = await new ContentDialog
            {
                Title = "确认移动单元格",
                Content = new WorksPasteReview
                {
                    Summary = $"移动到{target}的 {preview.Destination}。",
                    Details = $"将替换 {preview.OverwrittenCells} 个已使用的单元格和 {preview.OverwrittenObjects} 个备注、合并区域或其他对象。",
                    DetailsVisibility = Visibility.Visible
                },
                PrimaryButtonText = "移动并覆盖", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
            }.ShowAsync();
            return choice == ContentDialogResult.Primary;
        }
        finally { _reviewingClipboard = false; }
    }

    private void FillGridRange(CellGrid grid, Worksheet sheet, CellRange sample, CellRange area, WorksheetFillMode mode, bool visibleOnly)
    {
        if (!HasSheetGroup)
        {
            SubmitValidatedInput(new AutoFillWorksheetRange(sheet.Id, sample, area, mode, visibleOnly), () => SelectEditedRange(grid, area, "已填充"));
            return;
        }
        var calculation = _calculation;
        var visible = visibleOnly && calculation is not null ? ExcelSdk.ProjectVisibleSelection(calculation, sheet.Id, area) : null;
        ApplyGroupCells(area.Count, (book, member) =>
        {
            if (visible is not null && calculation is not null)
            {
                var target = ExcelSdk.ProjectVisibleSelection(calculation, member.Id, area);
                if (!target.Rows.SequenceEqual(visible.Rows) || !target.Columns.SequenceEqual(visible.Columns))
                    throw new InvalidOperationException("组内工作表的可见填充行列不同。请调整筛选或关闭仅填充可见单元格。");
            }
            return new AutoFillWorksheetRange(member.Id, sample, area, mode, visibleOnly).Prepare(book, calculation);
        }, () => SelectEditedRange(grid, area, "已填充组内工作表"));
    }

    private void SelectEditedRange(CellGrid grid, CellRange range, string action)
    {
        grid.Select(range.Start, range.End, scroll: false);
        SetStatus($"{action} · {range}");
    }

    private sealed record CutTicket(Guid Token, WeakReference<ExcelEditor> Owner, WeakReference<DocumentSession> SourceSession,
        long Revision, Guid SourceSheetId, CellRange Source)
    {
        internal void RefreshOwner()
        {
            if (!Owner.TryGetTarget(out var editor)) return;
            void Refresh() => editor.RefreshCutOutline(editor.Session?.Snapshot);
            if (editor.Dispatcher.CheckAccess()) Refresh();
            else editor.Dispatcher.BeginInvoke(Refresh);
        }
    }

    private sealed class RangeFillTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private bool _open, _visibleOnly = true;
        private int _directionIndex, _modeIndex;
        private string _sampleSize = "1", _message = "";

        internal RangeFillTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                IsOpen = !IsOpen;
                if (IsOpen) _owner._tools.PasteSpecial.Close();
            }, () => _owner.CanEdit && _owner._grid is not null);
            Dismiss = new(() => { Close(); owner.Activate(); });
            Apply = new(Fill, () => IsOpen && _owner.CanEdit && _owner._grid is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand Apply { get; }
        public bool IsOpen
        {
            get => _open;
            private set { if (Set(ref _open, value)) { Notify(nameof(PanelVisibility)); Apply.Requery(); } }
        }
        public Visibility PanelVisibility => UiState.Visible(IsOpen);
        public string Selection => _owner._grid?.Selection.ToString() ?? "";
        public int DirectionIndex { get => _directionIndex; set { if (value is 0 or 1) Set(ref _directionIndex, value); } }
        public int ModeIndex { get => _modeIndex; set { if (value is >= 0 and <= 7) Set(ref _modeIndex, value); } }
        public string SampleSize { get => _sampleSize; set => Set(ref _sampleSize, value); }
        public bool VisibleOnly { get => _visibleOnly; set => Set(ref _visibleOnly, value); }
        public string Message
        {
            get => _message;
            private set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }
        public Visibility MessageVisibility => UiState.Visible(Message.Length != 0);

        internal void Refresh() => Notify(nameof(Selection));
        internal void Requery() { if (!_owner.CanEdit) Close(); Toggle.Requery(); Apply.Requery(); }
        internal void Close() { IsOpen = false; Message = ""; }

        private void Fill()
        {
            if (!_owner.RequireSingleArea()) return;
            if (_owner._grid is not { } grid || _owner.ActiveSheet is not { } sheet) return;
            Message = "";
            _owner.CommitPendingInput();
            var area = grid.Selection;
            if (!int.TryParse(SampleSize, NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count < 1 || area.Count > 20_000)
            { Message = "请输入正整数样本数，选区最多包含 20,000 个单元格。"; return; }
            bool vertical = DirectionIndex == 0;
            int start = vertical ? area.Top : area.Left, last = vertical ? area.Bottom : area.Right;
            var rowVisibility = VisibleOnly ? _owner._calculation?.GetRowVisibility(sheet.Id) ?? WorksheetRowVisibility.All : WorksheetRowVisibility.All;
            var columnVisibility = VisibleOnly ? _owner._calculation?.GetColumnVisibility(sheet.Id) ?? WorksheetColumnVisibility.All : WorksheetColumnVisibility.All;
            if (VisibleOnly && !rowVisibility.IsComplete) { Message = "无法计算筛选后的可见区域。"; return; }
            int firstRank = vertical ? rowVisibility.CountBefore(start) : columnVisibility.CountBefore(start);
            int endRank = vertical ? rowVisibility.CountBefore(last + 1) : columnVisibility.CountBefore(last + 1);
            if (count >= endRank - firstRank) { Message = "请在样本之外保留要填充的行或列。"; return; }
            int edge = vertical ? rowVisibility.RowAt(firstRank + count - 1) : columnVisibility.ColumnAt(firstRank + count - 1);
            var sample = new CellRange(new(area.Top, area.Left), vertical ? new(edge, area.Right) : new(area.Bottom, edge));
            _owner.FillGridRange(grid, sheet, sample, area, (WorksheetFillMode)ModeIndex, VisibleOnly);
        }
    }
}
