using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private WorksheetNoteMarkers? _noteMarkers;

    private void RefreshNoteMarkers(object? sender, EventArgs e) => _noteMarkers?.InvalidateVisual();

    private sealed class NoteTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private ImmutableDictionary<CellAddress, WorksheetNote>? _previousNotes;
        private WorksheetNote? _original;
        private Guid _sheetId;
        private CellAddress _address;
        private long _selectedRevision;
        private bool _open, _pinned, _stale;
        private string _author = "", _text = "", _status = "";
        private ImmutableArray<NoteLocation> _locations = [];

        internal NoteTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePanel, () => owner.ActiveSheet is not null && owner._grid is not null);
            Save = new(SaveNote, () => CanWrite && IsDirty && !string.IsNullOrWhiteSpace(Author) && !string.IsNullOrWhiteSpace(Text));
            Remove = new(RemoveNote, () => CanWrite && _original is not null);
            Revert = new(UseSelection, () => IsDirty || _stale);
            Locate = new(value => { if (value is NoteLocation item) GoTo(item); }, _ => !IsDirty && owner._grid is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Save { get; }
        public WorksCommand Remove { get; }
        public WorksCommand Revert { get; }
        public WorksCommand Locate { get; }
        public string Address => _address.ToString();
        public string Status { get => _status; private set => Set(ref _status, value); }
        public bool CanWrite => !_stale && !_owner.HasSheetGroup && _owner.CanEdit && _owner.ActiveSheet is { Protection: null } sheet &&
            sheet.Id == _sheetId && !sheet.CommentThreads.ContainsKey(_address);
        public bool IsReadOnly => !CanWrite;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public ImmutableArray<NoteLocation> Locations => _locations;
        public Visibility LocationsVisibility => UiState.Visible(!_locations.IsEmpty);
        public string LocationsCaption => _previousNotes?.Count > 250 ? "前 250 条备注 · 其余可按地址定位" : "当前工作表";
        public string Author { get => _author; set { if (Set(ref _author, value)) RefreshCommands(); } }
        public string Text { get => _text; set { if (Set(ref _text, value)) RefreshCommands(); } }
        public bool Pinned { get => _pinned; set { if (Set(ref _pinned, value)) RefreshCommands(); } }
        public bool IsOpen
        {
            get => _open;
            private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); }
        }

        private bool IsDirty => Author != (_original?.Author ?? "") || Text != (_original?.Text ?? "") ||
            Pinned != (_original?.IsPinned ?? false);

        internal void Refresh(Worksheet sheet, CellAddress address)
        {
            if (!IsOpen) { Toggle.Requery(); return; }
            if (sheet.Notes != _previousNotes)
            {
                _previousNotes = sheet.Notes;
                _locations = sheet.Notes.OrderBy(pair => pair.Key.Row).ThenBy(pair => pair.Key.Column)
                    .Take(250).Select(pair => new NoteLocation(pair.Key, pair.Value.Author, Locate)).ToImmutableArray();
                Notify(nameof(Locations));
                Notify(nameof(LocationsVisibility));
                Notify(nameof(LocationsCaption));
            }
            long revision = _owner.Session?.Snapshot.Revision ?? 0;
            if (_sheetId != sheet.Id || !IsDirty)
            {
                var note = sheet.Notes.GetValueOrDefault(address);
                if (_sheetId != sheet.Id || _address != address || note != _original || _stale)
                    Load(sheet, address, note, revision);
                _selectedRevision = revision;
            }
            else if (_original is { } original)
            {
                _stale = sheet.Notes.GetValueOrDefault(_address) != original;
                if (_stale)
                {
                    var location = sheet.Notes.FirstOrDefault(pair => pair.Value.Id == original.Id);
                    _stale = location.Value != original;
                    if (!_stale) { _address = location.Key; Notify(nameof(Address)); }
                }
            }
            else _stale = _selectedRevision != revision || sheet.Notes.ContainsKey(_address);
            if (_stale) MarkStale();
            else RefreshCommands();
        }

        internal void Close() => IsOpen = false;

        internal void ResetSheet()
        {
            Close();
            _sheetId = Guid.Empty;
            _previousNotes = null;
            _locations = [];
            _original = null;
            _author = _text = "";
            _pinned = _stale = false;
        }

        internal void RefreshCommands()
        {
            Toggle.Requery();
            Save.Requery();
            Remove.Requery();
            Revert.Requery();
            Locate.Requery();
            Notify(nameof(CanWrite));
            Notify(nameof(IsReadOnly));
        }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); return; }
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close();
            tools.Validation.Close();
            tools.Conditions.Close();
            tools.Filters.Close();
            tools.Tables.Close();
            tools.Print.Close();
            tools.Protection.Close();
            tools.Cleanup.Close();
            tools.Charts.Close();
            tools.Comments.Close();
            tools.Sparklines.Close();
            tools.Audit.Close();
            tools.Outline.Close();
            IsOpen = true;
            if (_owner.ActiveSheet is { } sheet && _owner._grid is { } grid)
                Refresh(sheet, grid.Anchor);
        }

        private void UseSelection()
        {
            if (_owner.ActiveSheet is { } sheet && _owner._grid is { } grid)
                Load(sheet, grid.Anchor, sheet.Notes.GetValueOrDefault(grid.Anchor), _owner.Session?.Snapshot.Revision ?? 0);
        }

        private void GoTo(NoteLocation item)
        {
            if (_owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            grid.Select(item.Cell, item.Cell, scroll: true);
            Load(sheet, item.Cell, sheet.Notes.GetValueOrDefault(item.Cell), _owner.Session?.Snapshot.Revision ?? 0);
        }

        private void Load(Worksheet sheet, CellAddress address, WorksheetNote? note, long revision)
        {
            _sheetId = sheet.Id;
            _address = address;
            _original = note;
            _stale = false;
            _selectedRevision = revision;
            _author = note?.Author ?? "";
            _text = note?.Text ?? "";
            _pinned = note?.IsPinned ?? false;
            Status = sheet.CommentThreads.ContainsKey(address) ? "请在审阅栏打开此位置的线程批注。"
                : note is null ? "所选单元格没有备注。" : "";
            Notify(nameof(Address));
            Notify(nameof(Author));
            Notify(nameof(Text));
            Notify(nameof(Pinned));
            RefreshCommands();
        }

        private void SaveNote()
        {
            if (!CanWrite || _owner.ActiveSheet is not { } sheet) return;
            var note = new WorksheetNote(_original?.Id ?? Guid.NewGuid(), Author.Trim(), Text, Pinned);
            if (!ApplyNote(sheet.Id, note)) return;
            if (_owner.ActiveSheet is { } updated)
                Load(updated, _address, note, _owner.Session?.Snapshot.Revision ?? 0);
            Status = "备注已保存";
        }

        private void RemoveNote()
        {
            if (!CanWrite || _original is null || _owner.ActiveSheet is not { } sheet ||
                !ApplyNote(sheet.Id, null)) return;
            if (_owner.ActiveSheet is { } updated)
                Load(updated, _address, null, _owner.Session?.Snapshot.Revision ?? 0);
            Status = "备注已删除";
        }

        private bool ApplyNote(Guid sheetId, WorksheetNote? note)
        {
            if (_owner.Session is not { IsReadOnly: false } session) return false;
            var snapshot = session.Snapshot;
            var sheet = (snapshot.Document as WorkbookDocument)?.Sheets.FirstOrDefault(item => item.Id == sheetId);
            if (sheet is null || sheet.Notes.GetValueOrDefault(_address) != _original ||
                _original is null && snapshot.Revision != _selectedRevision)
            {
                MarkStale();
                return false;
            }
            try { return session.Execute(EditCommand.Create(snapshot, new SetWorksheetNote(sheetId, _address, note), "Desktop")).Changed; }
            catch (Exception error) { Status = error.Message; return false; }
        }

        private void MarkStale()
        {
            _stale = true;
            Status = "工作表已更新。请放弃草稿后重新选择备注。";
            RefreshCommands();
        }
    }

    private sealed class NoteLocation(CellAddress cell, string author, WorksCommand command)
    {
        internal CellAddress Cell { get; } = cell;
        public string Address => Cell.ToString();
        public string Author { get; } = author;
        public string Label => $"定位 {Address} 备注";
        public WorksCommand Command { get; } = command;
    }
}
