using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private void ClipboardShortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && CancelCut(announce: true)) { e.Handled = true; return; }
        const ModifierKeys shortcut = ModifierKeys.Control | ModifierKeys.Alt;
        if (e.Key != Key.V || (e.KeyboardModifiers & shortcut) != shortcut || !_tools.PasteSpecial.Toggle.CanExecute(null)) return;
        _tools.PasteSpecial.Toggle.Execute(null);
        e.Handled = true;
    }

    private static WorksheetCellClipboard? ReadWorksheetClipboard(IDataObject data)
    {
        const string format = WorksheetCellClipboard.ClipboardFormat;
        if (!data.GetDataPresent(format, autoConvert: false)) return null;
        return data.GetData(format, autoConvert: false) is byte[] bytes
            ? WorksheetCellClipboard.Decode(bytes.AsSpan().TrimEnd((byte)0))
            : throw new InvalidDataException("无法读取剪贴板中的工作表数据。");
    }

    private static void CopyToSystemClipboard(WorksheetCellClipboard source, Guid? cutMarker = null)
    {
        var data = new DataObject();
        data.SetData(WorksheetCellClipboard.ClipboardFormat, source.Encode(), autoConvert: false);
        if (cutMarker is { } marker) data.SetData(CutMarkerFormat, marker.ToByteArray(), autoConvert: false);
        data.SetData(DataFormats.UnicodeText, source.ToDelimitedText());
        if (InterchangeTable(source) is { } table)
        {
            data.SetData(WorksClipboard.TableFormat, WorksClipboard.EncodeTable(table), autoConvert: false);
            data.SetData(DataFormats.Html, WorksClipboard.TableHtml(table));
        }
        Clipboard.SetDataObject(data, copy: true);
    }

    private static WorksTableClipboard? InterchangeTable(WorksheetCellClipboard source)
    {
        var merged = source.Merges.Select(merge => new CellRange(
            new(source.Rows.BinarySearch(merge.Range.Top), source.Columns.BinarySearch(merge.Range.Left)),
            new(source.Rows.BinarySearch(merge.Range.Bottom), source.Columns.BinarySearch(merge.Range.Right)))).ToImmutableArray();
        var vertical = merged.Where(range => range.Bottom != range.Top).ToImmutableArray();
        var horizontal = merged.Where(range => range.Bottom == range.Top).ToDictionary(range => range.Start);
        var mergeMap = new TableMergeMap(vertical, source.Rows.Length, source.Columns.Length);
        var rows = ImmutableArray.CreateBuilder<WorksTableClipboardRow>(source.Rows.Length);
        for (int row = 0; row < source.Rows.Length; row++)
        {
            var cells = ImmutableArray.CreateBuilder<WorksTableClipboardCell>();
            for (int column = 0; column < source.Columns.Length;)
            {
                var merge = mergeMap.At(row, column);
                if (merge is null && horizontal.TryGetValue(new(row, column), out var sameRow)) merge = sameRow;
                int span = merge is { } area ? area.Right - area.Left + 1 : 1;
                var item = source.At(row, column);
                var style = item.Source?.Style;
                string text = merge is { } covered && row != covered.Top ? "" :
                    item.Calculated.Display(style, CultureInfo.InvariantCulture, source.DateSystem);
                if (style is not null)
                    style = style with
                    {
                        NumberFormat = CellNumberFormat.General,
                        NumberFormatCode = null, BuiltInNumberFormatId = null,
                        HorizontalAlignment = style.HorizontalAlignment == CellHorizontalAlignment.CenterAcross ? CellHorizontalAlignment.Center : style.HorizontalAlignment,
                        Color = WorksClipboard.ValidColor(style.Color) ? style.Color : null,
                        Fill = WorksClipboard.ValidColor(style.Fill) ? style.Fill : null
                    };
                cells.Add(new(text, span, style, []));
                column += span;
            }
            rows.Add(new(cells.ToImmutable(), Header: false));
        }
        var table = new WorksTableClipboard([.. Enumerable.Repeat(WorksheetGridLayout.ColumnWidth * WorksheetGridLayout.PointsPerPixel, source.Columns.Length)],
            rows.MoveToImmutable(), ImmutableDictionary<Guid, RasterAsset>.Empty, [])
        { VerticalMerges = vertical };
        try { WorksClipboard.Validate(table); }
        catch (InvalidDataException) { return null; }
        return table;
    }

    private void PasteWorksheetCells(CellGrid grid, Worksheet sheet, DocumentSnapshot snapshot,
        WorksheetCellClipboard source, WorksheetCellPasteOptions options)
    {
        if (!RequireSingleArea()) return;
        if (HasSheetGroup)
        {
            var range = default(CellRange);
            int convertedDates = 0;
            ApplyGroupPlan(snapshot, targets =>
            {
                var plan = ExcelSdk.PlanGroupPaste(snapshot, targets, grid.Anchor, source, options);
                range = plan.Range;
                convertedDates = plan.ConvertedDateCells;
                return plan.Edit;
            }, () => SelectEditedRange(grid, range, "已粘贴到组内工作表" + DateConversionStatus(convertedDates)));
            return;
        }
        var preview = ExcelSdk.PreviewPasteCells(snapshot, sheet.Id, grid.Anchor, source, options);
        SubmitValidatedInput(preview.Edit, () =>
        {
            grid.Select(preview.Range.Start, preview.Range.End, scroll: false);
            string imported = preview.ImportedNames.IsEmpty ? "" : $" · 导入 {preview.ImportedNames.Length} 个名称";
            SetStatus($"已粘贴到 {preview.Range}{imported}{DateConversionStatus(preview.ConvertedDateCells)}");
        }, snapshot);
    }

    private static string DateConversionStatus(int count) => count > 0 ? $" · 已换算 {count} 个日期值" : "";

    private sealed class PasteTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private WorksheetCellClipboard? _source;
        private bool _isOpen, _transpose, _skipBlanks, _visibleOnly, _preserveDateSerials;
        private int _modeIndex;
        private string _message = "";

        internal PasteTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() => { if (IsOpen) Close(); else Open(); }, () => owner.CanEdit && owner._grid is not null);
            Dismiss = new(() => { Close(); owner.Activate(); });
            Apply = new(Paste, () => IsOpen && _source is not null && owner.CanEdit && owner._grid is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand Apply { get; }
        public bool IsOpen
        {
            get => _isOpen;
            private set { if (Set(ref _isOpen, value)) Notify(nameof(PanelVisibility)); }
        }
        public Visibility PanelVisibility => UiState.Visible(IsOpen);
        public string SourceSize => _source is { } source ? $"{source.Rows.Length} 行 × {source.Columns.Length} 列" : "";
        public string Destination => _owner._grid?.Anchor.ToString() ?? "";
        public int ModeIndex
        {
            get => _modeIndex;
            set
            {
                if (value is >= 0 and <= 3 && Set(ref _modeIndex, value)) Notify(nameof(DateSerialOptionVisibility));
            }
        }
        public bool Transpose { get => _transpose; set => Set(ref _transpose, value); }
        public bool SkipBlanks { get => _skipBlanks; set => Set(ref _skipBlanks, value); }
        public bool VisibleOnly { get => _visibleOnly; set => Set(ref _visibleOnly, value); }
        public bool PreserveDateSerials { get => _preserveDateSerials; set => Set(ref _preserveDateSerials, value); }
        public Visibility DateSerialOptionVisibility => UiState.Visible(ModeIndex != (int)WorksheetCellPasteMode.Formats &&
            _source is { } source && _owner._workbook is { } book && source.DateSystem != book.DateSystem);
        public string Message
        {
            get => _message;
            private set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }
        public Visibility MessageVisibility => UiState.Visible(Message.Length != 0);

        internal void RefreshTarget()
        {
            Notify(nameof(Destination));
            Notify(nameof(DateSerialOptionVisibility));
        }

        internal void Requery()
        {
            if (!_owner.CanEdit) Close();
            Toggle.Requery();
            Apply.Requery();
        }

        internal void Close()
        {
            _source = null;
            IsOpen = false;
            Apply.Requery();
        }

        private void Open()
        {
            _owner._tools.RangeFill.Close();
            IsOpen = true;
            ModeIndex = 0;
            Transpose = false;
            SkipBlanks = false;
            VisibleOnly = false;
            PreserveDateSerials = false;
            try
            {
                if (Clipboard.GetDataObject() is { } data)
                {
                    var marker = ReadCutMarker(data);
                    if (marker is not null && (marker == _owner._pendingCut?.Token || marker == _owner._lastMovedCut))
                        Message = "请用普通粘贴移动剪切区域。";
                    else
                    {
                        _source = ReadWorksheetClipboard(data);
                        Message = _source is null ? "请先复制工作表单元格。" : "";
                    }
                }
                else Message = "请先复制工作表单元格。";
            }
            catch (Exception error) when (error is not OutOfMemoryException) { Message = error.Message; }
            Notify(nameof(SourceSize));
            RefreshTarget();
            Apply.Requery();
        }

        private void Paste()
        {
            if (_source is not { } source || _owner._grid is not { } grid || _owner.Session is not { } session ||
                _owner._reviewingClipboard || _owner._pastingImages) return;
            try
            {
                _owner.CommitPendingInput();
                if (_owner.ActiveSheet is not { } sheet) return;
                var options = new WorksheetCellPasteOptions((WorksheetCellPasteMode)ModeIndex, Transpose, SkipBlanks, VisibleOnly)
                {
                    PreserveDateSerials = PreserveDateSerials
                };
                _owner.PasteWorksheetCells(grid, sheet, session.Snapshot, source, options);
                Close();
                _owner.Activate();
            }
            catch (Exception error) when (error is not OutOfMemoryException) { Message = error.Message; }
        }
    }
}
