using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private CellDataCard? _dataCard;

    private sealed class DataCardTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Guid _sheetId;
        private CellRange _selection;
        private long _revision;
        private bool _open, _preview;

        internal DataCardTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(ToggleCard, () => _open || CanShow);
            Create = new(CreateCard, () => SingleSheet && _owner.CanEdit && _owner._grid is { HasMultipleAreas: false });
            AddPicture = new(() => _ = PickImage(), () => SingleSheet && _owner._grid is { Selection.Count: 1 } grid &&
                _owner.ActiveSheet is { } sheet && Vacant(sheet, grid.Anchor));
        }

        private bool SingleSheet => _owner._dataCard is not null && _owner.ActiveSheet is { IsChartSheet: false } && !_owner.HasSheetGroup;
        private bool CanShow => SingleSheet && _owner._grid is { HasMultipleAreas: false } grid &&
            _owner.ActiveSheet!.Cells.GetValueOrDefault(grid.Anchor)?.RichValue is not null;
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility EntryVisibility => UiState.Visible(CanShow);
        public WorksCommand Toggle { get; }
        public WorksCommand Create { get; }
        public WorksCommand AddPicture { get; }

        internal void Refresh()
        {
            Notify(nameof(EntryVisibility));
            Toggle.Requery();
            Create.Requery();
            AddPicture.Requery();
            if (!_open) return;
            if (!SingleSheet || _owner.ActiveSheet is not { } sheet || sheet.Id != _sheetId ||
                _owner._grid is not { } grid || grid.HasMultipleAreas || _selection != grid.Selection)
            { Close(); return; }
            if (_owner.Session?.Snapshot.Revision == _revision) return;
            if (_preview || !CanShow) Close();
            else Show(sheet, grid, sheet.Cells[grid.Anchor].RichValue!, grid.Anchor, false);
        }

        internal void Close(bool focus = false)
        {
            if (!_open) return;
            _open = _preview = false;
            _owner._dataCard?.Present(null, null);
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            Toggle.Requery();
            if (focus) _owner.FocusCurrentSheet();
        }

        private void ToggleCard()
        {
            if (_open) { Close(true); return; }
            if (!_owner.TryCommitPendingInput() || !CanShow || _owner._grid is not { } grid ||
                _owner.ActiveSheet is not { } sheet || sheet.Cells[grid.Anchor].RichValue is not { } value) return;
            Show(sheet, grid, value, grid.Anchor, false);
        }

        private bool Vacant(Worksheet sheet, CellAddress address) =>
            _owner.CanEdit && address.IsValid && WorksheetProtectionPolicy.CanWriteCell(sheet, address) &&
            sheet.Cells.GetValueOrDefault(address) is null or { Input.Length: 0, ValueKind: CellValueKind.Auto } &&
            sheet.MergeAt(address) is null && sheet.PivotAt(address) is null && sheet.DataTableAt(address) is null &&
            sheet.ArrayFormulaAt(address) is null && _owner._calculation?.IsCalculatedDestination(sheet.Id, address) != true;

        private CellAddress? NextPosition(Worksheet sheet, CellAddress address)
        {
            if (!_owner.CanEdit) return null;
            for (int offset = 1; offset <= 128; offset++)
            {
                var next = new CellAddress(address.Row, address.Column + offset);
                if (!next.IsValid) break;
                if (Vacant(sheet, next) && _owner._calculation?.GetColumnVisibility(sheet.Id).IsVisible(next.Column) != false) return next;
            }
            return null;
        }

        private void CreateCard()
        {
            if (!_owner.TryCommitPendingInput() || !SingleSheet || _owner._grid is not { } grid ||
                _owner.ActiveSheet is not { } sheet || _owner._workbook is not { } book) return;
            try
            {
                var card = ExcelSdk.CaptureDataCard(book, sheet.Id, grid.Selection);
                var address = new CellAddress(grid.Selection.Bottom, grid.Selection.Right);
                if (NextPosition(sheet, address) is not { } destination)
                    throw new InvalidOperationException("请在记录右侧留出一个可编辑的空白单元格。");
                Show(sheet, grid, card, destination, true);
            }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException)
            { _owner.Report?.Invoke(error.Message); }
        }

        private async Task PickImage()
        {
            if (!_owner.TryCommitPendingInput() || !SingleSheet || _owner.Session is not { } session ||
                _owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid || Window.GetWindow(_owner) is not { } window) return;
            var snapshot = session.Snapshot;
            var anchor = grid.Anchor;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "将图片放入空白单元格", Filter = "PNG 或 JPEG 图片|*.png;*.jpg;*.jpeg" };
            if (dialog.ShowDialog(window) != true) return;
            try
            {
                var image = await RasterAsset.OpenAsync(dialog.FileName);
                if (_owner.Session != session || session.Snapshot.Revision != snapshot.Revision || _owner._grid != grid ||
                    !SingleSheet || _owner.ActiveSheet != sheet || grid.Anchor != anchor || !Vacant(sheet, anchor))
                { _owner.Report?.Invoke("选区或内容已变化，请重新选择图片。"); return; }
                string name = Path.GetFileNameWithoutExtension(dialog.FileName);
                Show(sheet, grid, WorksheetRichValue.Image(image, string.IsNullOrWhiteSpace(name) ? "单元格图像" : name), anchor, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
            { _owner.Report?.Invoke("无法打开图片。请选择有效的 PNG 或 JPEG。"); }
        }

        private void Show(Worksheet sheet, CellGrid grid, WorksheetRichValue value, CellAddress address, bool preview)
        {
            if (_owner._dataCard is not { } control || _owner.Session?.Snapshot is not { } snapshot) return;
            _owner._tools.Embedded.Close();
            bool focus = !_open || preview;
            _preview = preview;
            _sheetId = sheet.Id;
            _revision = snapshot.Revision;
            _selection = grid.Selection;
            var destination = preview ? address : NextPosition(sheet, address);
            bool convert = !preview && _owner.CanEdit && WorksheetProtectionPolicy.CanWriteCell(sheet, address);
            _open = true;
            control.Present(value, new(preview ? WorksheetSelection.AddressText(grid.Selection) : _owner.DisplayAddress(address),
                destination, preview, () => Close(true),
                !preview && destination is { } target ? field => Apply(target, field) : null,
                convert ? () => Apply(address, null) : null, preview ? () => Apply(address, null) : null));
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            if (focus) control.FocusClose();

            void Apply(CellAddress target, WorksheetValueField? field)
            {
                if (!_open || !SingleSheet || _owner.Session?.Snapshot.Revision != snapshot.Revision ||
                    _owner._grid != grid || _owner.ActiveSheet?.Id != sheet.Id || _selection != grid.Selection ||
                    !_owner.TryCommitPendingInput() || _owner.Session?.Snapshot.Revision != snapshot.Revision)
                { Close(); _owner.Report?.Invoke("单元格已变化，请重新打开数据卡片。"); return; }
                if ((preview || field is not null) && !Vacant(sheet, target))
                { control.Report("目标已不可用，请重新选择。"); return; }
                var edit = field is null ? ExcelSdk.ReplaceCard(sheet, address, preview ? value : null) :
                    ExcelSdk.ReferenceField(sheet, address, field.Name, target);
                _owner.SubmitValidatedInput(edit, () =>
                {
                    Close();
                    grid.Select(target, target, scroll: true);
                    _owner.FocusCurrentSheet();
                }, snapshot);
            }
        }
    }
}
