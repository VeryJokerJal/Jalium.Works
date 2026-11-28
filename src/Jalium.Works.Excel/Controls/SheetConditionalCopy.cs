using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class ConditionalCopyTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private readonly Action _formChanged;
        private DocumentSession? _session;
        private DocumentSnapshot? _snapshot;
        private Worksheet? _sourceSheet;
        private CellRange _sourceRange;
        private Guid _copyId;
        private int _destinationIndex;
        private string _address = "", _status = "";
        private CopyWorksheetConditionalFormats? _command;
        private WorksheetConditionalFormatCopyPreview _preview;

        internal ConditionalCopyTools(ExcelEditor owner, Action formChanged)
        {
            _owner = owner;
            _formChanged = formChanged;
            Open = new(Show, CanOpen);
            Cancel = new(Close);
            Apply = new(Commit, () => _command is not null && _owner.CanEdit && IsCurrent);
            UseActiveCell = new(SelectAddress, () => IsOpen && _owner._grid is not null);
        }

        public WorksCommand Open { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Apply { get; }
        public WorksCommand UseActiveCell { get; }
        public bool IsOpen => _snapshot is not null;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public string Source => _sourceSheet is not null ? $"{_sourceSheet.Name} · {_sourceRange}" : "";
        public string[] Sheets { get; private set; } = [];
        public string Status { get => _status; private set => Set(ref _status, value); }

        public string Address
        {
            get => _address;
            set { if (Set(ref _address, value)) Review(); }
        }

        public int DestinationIndex
        {
            get => _destinationIndex;
            set
            {
                if (value >= 0 && value < Sheets.Length && Set(ref _destinationIndex, value)) Review();
            }
        }

        private bool IsCurrent => ReferenceEquals(_owner.Session, _session) && ReferenceEquals(_session?.Snapshot, _snapshot);

        private bool CanOpen() => _owner.CanEdit && _owner.Session is not null &&
            _owner.ActiveSheet is { } sheet && _owner._grid is { } grid &&
            sheet.ConditionalFormats.Any(rule => rule.Areas.Any(area => area.Intersects(grid.Selection)));

        private void Show()
        {
            _owner.CommitPendingInput();
            if (!CanOpen() || _owner.Session is not { } session || _owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid)
                return;
            var snapshot = session.Snapshot;
            if (snapshot.Document is not WorkbookDocument workbook) return;
            _session = session;
            _snapshot = snapshot;
            _sourceSheet = sheet;
            _sourceRange = grid.Selection;
            _copyId = Guid.NewGuid();
            _command = null;
            Sheets = [.. workbook.Sheets.Select(item => item.Name)];
            _destinationIndex = DocumentValidation.IndexOf(workbook.Sheets, item => item.Id == sheet.Id);
            _address = "";
            Notify(nameof(Sheets)); Notify(nameof(DestinationIndex)); Notify(nameof(Address));
            Notify(nameof(Source)); Notify(nameof(Visibility));
            Review();
            _formChanged();
        }

        internal void Close()
        {
            if (!IsOpen) return;
            _session = null;
            _snapshot = null;
            _sourceSheet = null;
            _command = null;
            Notify(nameof(Visibility));
            _formChanged();
        }

        private void SelectAddress()
        {
            if (_owner._grid is not { } grid || _owner.ActiveSheet is not { } active) return;
            DestinationIndex = Array.IndexOf(Sheets, active.Name);
            Address = grid.Anchor.ToString();
        }

        internal void Requery()
        {
            Open.Requery(); UseActiveCell.Requery(); Apply.Requery();
            if (IsOpen && !IsCurrent) Status = "工作簿已更新，请重新复制当前选区。";
        }

        private void Review()
        {
            _command = null;
            Status = "输入目标区域的起始单元格。";
            if (!IsCurrent) Status = "工作簿已更新，请重新复制当前选区。";
            else if (_snapshot?.Document is WorkbookDocument workbook && _sourceSheet is { } sheet &&
                !string.IsNullOrWhiteSpace(Address))
            {
                if (!CellAddress.TryParse(Address, out var start)) Status = "请输入有效的单元格地址，例如 E3。";
                else
                {
                    try
                    {
                        var copy = new CopyWorksheetConditionalFormats(sheet.Id, _sourceRange, workbook.Sheets[DestinationIndex].Id,
                            start, _copyId);
                        _preview = copy.Preview(workbook);
                        if (_preview.CopiedRules == 0) Status = "请选择不同的目标区域。";
                        else
                        {
                            _command = copy;
                            Status = $"将复制 {_preview.CopiedRules} 条规则至 {_preview.Destination}。" +
                                (_preview.AffectedRules > 0 ? $" 将替换目标区域内 {_preview.AffectedRules} 条已有规则。" : "");
                        }
                    }
                    catch (Exception error) when (error is InvalidDataException or ArgumentException or SpreadsheetProtectionException)
                    {
                        Status = error.Message;
                    }
                }
            }
            Apply.Requery();
        }

        private void Commit()
        {
            if (!_owner.RequireSingleWorksheet()) return;
            if (_session is not { } session || _snapshot is not { } basis || _command is not { } copy || !IsCurrent) return;
            var destination = _preview.Destination;
            try
            {
                if (!session.Execute(new EditCommand(copy.CopyId, basis.Document.Id, basis.Revision, "local", copy, "Desktop")).Changed)
                    return;
                Close();
                _owner.SelectSheet(copy.DestinationSheetId);
                _owner._grid?.Select(destination.Start, destination.End, scroll: true);
                _owner.SetStatus($"已复制条件规则 · {destination}");
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException)
            {
                Status = error.Message;
            }
        }
    }
}
