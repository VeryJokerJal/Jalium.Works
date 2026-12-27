using System.Globalization;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private void RefreshEmbeddedViews(Pane pane, Canvas overlay, WorksheetGridLayout layout, Worksheet sheet, Rect viewport)
    {
        if (sheet.EmbeddedObjects.IsEmpty && pane.Embedded.Count == 0) return;
        var visible = new HashSet<Guid>();
        foreach (var item in sheet.EmbeddedObjects)
        {
            if (!item.CanDisplay) continue;
            var bounds = pane.Grid.ProjectSheetBounds(layout.ChartBounds(item.Anchor!));
            if (bounds.IsEmpty || bounds.Left >= viewport.Right || bounds.Right <= viewport.Left ||
                bounds.Top >= viewport.Bottom || bounds.Bottom <= viewport.Top) continue;
            visible.Add(item.Id);
            if (!pane.Embedded.TryGetValue(item.Id, out var visual))
            {
                visual = new WorksheetEmbeddedObjectView { IsHitTestVisible = false };
                pane.Embedded.Add(item.Id, visual);
                overlay.Children.Add(visual);
            }
            var view = WorksheetEmbeddedObjects.Describe(sheet, item);
            if (view != visual.Preview)
            {
                visual.Preview = view;
                AutomationProperties.SetName(visual, $"{item.TypeName} · {item.Caption} {view.ValueText}");
                AutomationProperties.SetHelpText(visual, "Ctrl+Shift+F8 查看工作表对象。");
            }
            visual.IsSelected = _tools.Embedded.Selected == item.Id;
            visual.LayoutScale = pane.Grid.Zoom;
            visual.Width = bounds.Width;
            visual.Height = bounds.Height;
            Canvas.SetLeft(visual, bounds.Left);
            Canvas.SetTop(visual, bounds.Top);
            Panel.SetZIndex(visual, item.DrawingOrder);
        }
        RemoveEmbeddedViews(pane, overlay, visible);
    }

    private static void RemoveEmbeddedViews(Pane pane, Canvas overlay, HashSet<Guid> visible)
    {
        foreach (var id in pane.Embedded.Keys.Where(id => !visible.Contains(id)).ToArray())
        {
            overlay.Children.Remove(pane.Embedded[id]);
            pane.Embedded.Remove(id);
        }
    }

    private sealed class EmbeddedTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private DocumentSnapshot? _snapshot;
        private Guid _sheet;
        private int _index;
        private bool _available, _grouped, _compact;
        private string _draft = "", _message = "";
        private WorksheetEmbeddedView? _view;
        private WorksheetEmbeddedObject? Item => _view?.Object;
        private bool Writable => _view?.CanUpdateCell == true && _owner.CanEdit && !_owner.HasSheetGroup;
        private bool CheckBox => Item?.Control == WorksheetFormKind.CheckBox;
        private int Count => _owner.ActiveSheet?.EmbeddedObjects.Length ?? 0;

        internal EmbeddedTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() => { if (IsOpen) Close(true); else Open(); }, () => IsOpen || Count > 0);
            Previous = new(() => Navigate(-1), () => IsOpen && Count > 1);
            Next = new(() => Navigate(1), () => IsOpen && Count > 1);
            Locate = new(GoToObject, () => Item?.CanDisplay == true);
            SelectYes = new(() => Draft = "1", () => Writable && CheckBox);
            SelectNo = new(() => Draft = "0", () => Writable && CheckBox);
            Increase = new(() => Step(1), () => Writable && !CheckBox && (Number ?? int.MinValue) < Item!.Maximum);
            Decrease = new(() => Step(-1), () => Writable && !CheckBox && (Number ?? int.MaxValue) > Item!.Minimum);
            Apply = new(WriteCell, () => Writable && Number is { } number && number != _view?.Value);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Locate { get; }
        public WorksCommand SelectYes { get; }
        public WorksCommand SelectNo { get; }
        public WorksCommand Increase { get; }
        public WorksCommand Decrease { get; }
        public WorksCommand Apply { get; }
        internal Guid? Selected => Item?.Id;
        public bool IsOpen => _view is not null;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility EntryVisibility => UiState.Visible(Count != 0);
        public Visibility CheckVisibility => UiState.Visible(Writable && CheckBox);
        public Visibility NumberVisibility => UiState.Visible(Writable && !CheckBox);
        public Visibility ApplyVisibility => UiState.Visible(Writable);
        public Visibility NavigateVisibility => UiState.Visible(Count > 1);
        public Visibility MessageVisibility => UiState.Visible(Message.Length != 0);
        public Visibility PreviewVisibility => UiState.Visible(Item is { } item &&
            (item.Picture is not null || Writable && !_compact));
        public WorksheetEmbeddedView? Preview
        {
            get
            {
                if (!Writable || _view is not { } view || Number is not { } proposed) return _view;
                string caption = proposed == view.Value ? "当前状态" : "待确认";
                var preview = view with { Value = proposed };
                if (CheckBox) caption += "  ·  " + preview.ValueText;
                return preview with { Object = view.Object with { Caption = caption } };
            }
        }

        internal void Adapt(Size size)
        {
            bool compact = size.Width < 520 || size.Height < 668;
            if (_compact == compact) return;
            _compact = compact;
            Notify(nameof(PreviewVisibility));
        }
        public string Counter => $"{_index + 1} / {Count}";
        public string Type => Item is null ? "" : Writable ? Item.TypeName : $"{Item.TypeName} · 仅预览";
        public string Caption => Item?.Caption ?? "";
        public string Position => Item?.Anchor is { } pos ? _owner.DisplayAddress(pos.From.Cell) : "位置未知";
        public string Metadata => Item is { } item ? string.Join("  ·  ", new[] {
            item.CanDisplay ? Position : "未在表内显示", item.CanDisplay && item.PrintWithSheet ? "随表打印" : "不打印",
            item.Program }.Where(text => text.Length > 0)) : "";
        public string Rights => Writable ? "当前绑定值" : "显示值";
        public string Safety => Item is null ? "" : Item.Kind != WorksheetEmbeddedKind.FormControl ? _view!.Status :
            _owner.HasSheetGroup ? "已选择多张工作表，单独选择此表后才能写入。" :
            !_owner.CanEdit ? "会话为只读，无法更新单元格。" : _view!.Status;
        public string Current => Item?.LinkedCell is { } cell ?
            $"{_owner.DisplayAddress(cell)}    {(_view!.ValueText.Length > 0 ? _view.ValueText : "空白")}" : "";
        public Visibility LinkVisibility => UiState.Visible(Item?.LinkedCell is not null);
        public string Range => Item is { } item ? $"{item.Minimum} – {item.Maximum}    ·    步长 {item.Increment}" : "";
        public string Message => _message.Length == 0 && Writable && Number is null ?
            CheckBox ? "请选择一个状态。" : "请输入范围内的整数。" : _message;
        public string ApplyText => Item?.LinkedCell is { } cell && Number is { } value ?
            $"写入 {_owner.DisplayAddress(cell)}   ·   {(CheckBox ? value == 1 ? "TRUE" : "FALSE" : value.ToString(CultureInfo.InvariantCulture))}" :
            "确认写入";
        public bool IsYes => Number == 1;
        public bool IsNo => Number == 0;
        private int? Number => Item is { } item && WorksheetEmbeddedObjects.TryValue(item, _draft, out int value) ? value : null;
        public string Draft
        {
            get => _draft;
            set
            {
                if (!Set(ref _draft, value ?? "")) return;
                _message = "";
                RefreshDraft();
            }
        }

        internal bool Open(Guid? id = null)
        {
            if (!_owner.TryCommitPendingInput() || _owner.ActiveSheet is not { } sheet ||
                sheet.EmbeddedObjects.IsEmpty || _owner.Session?.Snapshot is not { } snapshot) return false;
            var tools = _owner._tools;
            tools.Charts.Close();
            tools.DataCards.Close();
            tools.Drawings.Reset();
            tools.CloseAnnotations();
            var hits = sheet.EmbeddedObjects;
            var preferred = id is { } requested ? hits.FirstOrDefault(item => item.Id == requested) :
                hits.FirstOrDefault(item => item.Anchor?.From.Cell == _owner._grid?.Anchor);
            Present(snapshot, sheet, preferred is null ? 0 : hits.IndexOf(preferred));
            var part = _owner.GetTemplateChild(Count > 1 ? "PART_NextObject" : "PART_CloseObjects") as Control;
            part?.Focus();
            return true;
        }

        internal void Refresh()
        {
            if (_available != (Count != 0))
            {
                _available = Count != 0;
                Notify(nameof(EntryVisibility));
                Toggle.Requery();
            }
            if (!IsOpen) return;
            if (_owner.ActiveSheet is not { } sheet || sheet.Id != _sheet || _owner.Session?.Snapshot is not { } snapshot ||
                sheet.EmbeddedObjects.FirstOrDefault(item => item.Id == Selected) is not { } selected)
            { Close(); return; }
            if (!ReferenceEquals(snapshot, _snapshot) || _grouped != _owner.HasSheetGroup)
                Present(snapshot, sheet, sheet.EmbeddedObjects.IndexOf(selected));
        }

        internal void Close(bool focus = false)
        {
            if (!IsOpen) return;
            _snapshot = null;
            _view = null;
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            Notify(nameof(Preview));
            Toggle.Requery();
            _owner.RefreshChartOverlay();
            if (focus) _owner.FocusCurrentSheet();
        }

        private void Navigate(int direction)
        {
            if (Count < 2 || _owner.ActiveSheet is not { } sheet || _owner.Session?.Snapshot is not { } snapshot) return;
            Present(snapshot, sheet, (_index + direction + Count) % Count);
            (_owner.GetTemplateChild("PART_ObjectScroll") as ScrollViewer)?.ScrollToVerticalOffset(0);
        }

        private void GoToObject()
        {
            if (Item?.Anchor is not { } pos || !_owner.TryCommitPendingInput()) return;
            _owner._grid?.Select(pos.From.Cell, pos.From.Cell, scroll: true);
            Close(true);
        }

        private void Present(DocumentSnapshot snapshot, Worksheet sheet, int index)
        {
            _snapshot = snapshot;
            _sheet = sheet.Id;
            _grouped = _owner.HasSheetGroup;
            _index = index;
            _view = WorksheetEmbeddedObjects.Describe(sheet, sheet.EmbeddedObjects[index]);
            if (_view.CanUpdateCell && _view.Object.LinkedCell is { } cell &&
                _owner._calculation?.IsCalculatedDestination(sheet.Id, cell) != false)
                _view = _view with { CanUpdateCell = false, Status = "关联单元格属于计算区域。" };
            _message = "";
            _draft = _view.Value?.ToString(CultureInfo.InvariantCulture) ?? "";
            foreach (string name in new[] { nameof(IsOpen), nameof(Visibility), nameof(NavigateVisibility),
                nameof(Counter), nameof(Type), nameof(Caption), nameof(Metadata), nameof(Rights), nameof(Safety),
                nameof(LinkVisibility), nameof(Current), nameof(Range), nameof(PreviewVisibility), nameof(Draft),
                nameof(CheckVisibility), nameof(NumberVisibility), nameof(ApplyVisibility) })
                Notify(name);
            foreach (var command in new[] { Toggle, Previous, Next, Locate, SelectYes, SelectNo }) command.Requery();
            RefreshDraft();
            _owner.RefreshChartOverlay();
        }

        private void RefreshDraft()
        {
            Notify(nameof(Preview));
            Notify(nameof(IsYes));
            Notify(nameof(IsNo));
            Notify(nameof(ApplyText));
            Notify(nameof(Message));
            Notify(nameof(MessageVisibility));
            Apply.Requery();
            Increase.Requery();
            Decrease.Requery();
        }

        private void Step(int direction)
        {
            if (Item is not { } item) return;
            int next = Number is { } n ? n + direction * item.Increment : _view?.Value ?? item.Minimum;
            Draft = Math.Clamp(next, item.Minimum, item.Maximum).ToString(CultureInfo.InvariantCulture);
        }

        private void WriteCell()
        {
            if (!Writable || Number is not { } value || Selected is not { } id || _snapshot is not { } snapshot ||
                _owner.Session is not { } session || !_owner.TryCommitPendingInput()) return;
            if (!ReferenceEquals(snapshot, session.Snapshot) || _owner.ActiveSheet is not { } sheet || sheet.Id != _sheet ||
                _owner.HasSheetGroup || _owner._calculation is not { } calculation || id != Selected)
            {
                Refresh();
                _message = "工作表已变化，请重新核对。";
                RefreshDraft();
                return;
            }
            try
            {
                var edit = ExcelSdk.ControlEdit(sheet, id, value, calculation, out var view);
                var result = session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
                Refresh();
                _message = result.Changed ? $"已更新 {view.Object.LinkedCell}，可撤销。" : "单元格值未变化。";
                _owner.SetStatus(_message);
                var focus = CheckBox ? (value == 1 ? "ObjectYes" : "ObjectNo") : "ObjectValue";
                (_owner.GetTemplateChild("PART_" + focus) as Control)?.Focus();
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or InvalidDataException)
            { _message = error.Message; }
            RefreshDraft();
        }
    }
}
