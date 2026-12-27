using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private readonly RasterImageStore _drawingImages = new();
    /// <summary>Decoded worksheet images for this editor, independent of workbook data.</summary>
    public IRasterImageCache ImageCache => _drawingImages;
    private ImmutableArray<WorksheetDrawing> _drawingsOnCanvas;

    private void ClearDrawingViews()
    {
        _drawingsOnCanvas = default;
        _drawingImages.Dispose();
    }

    private void RefreshWorksheetDrawingViews(Pane pane, Canvas overlay, WorksheetGridLayout layout, Worksheet sheet, Rect viewport)
    {
        var grid = pane.Grid;
        if (_drawingsOnCanvas != sheet.Drawings)
        {
            _drawingsOnCanvas = sheet.Drawings;
            _drawingImages.Update(sheet.Drawings.Where(item => item.Picture is not null).Select(item => item.Picture!)
                .DistinctBy(asset => asset.Id).ToDictionary(asset => asset.Id));
        }
        var visible = new HashSet<Guid>();
        foreach (var drawing in sheet.Drawings)
        {
            var bounds = grid.ProjectSheetBounds(layout.ChartBounds(drawing.Anchor));
            if (bounds.IsEmpty) continue;
            var visual = WorksheetDrawings.VisualBounds(drawing, new(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            if (visual.X >= viewport.Right || visual.X + visual.Width <= viewport.Left ||
                visual.Y >= viewport.Bottom || visual.Y + visual.Height <= viewport.Top) continue;
            visible.Add(drawing.Id);
            if (!pane.Drawings.TryGetValue(drawing.Id, out var view))
            {
                view = new WorksheetDrawingView { Images = _drawingImages, IsHitTestVisible = false };
                pane.Drawings.Add(drawing.Id, view);
                overlay.Children.Add(view);
            }
            view.Drawing = drawing;
            view.IsSelected = _tools.Drawings.IsOpen && _tools.Drawings.SelectedId == drawing.Id;
            view.LayoutScale = grid.Zoom;
            view.Width = bounds.Width;
            view.Height = bounds.Height;
            Canvas.SetLeft(view, bounds.X);
            Canvas.SetTop(view, bounds.Y);
            Panel.SetZIndex(view, drawing.DrawingOrder);
        }
        RemoveDrawingViews(pane, overlay, visible);
    }

    private static void RemoveDrawingViews(Pane pane, Canvas overlay, HashSet<Guid> visible)
    {
        foreach (var id in pane.Drawings.Keys.Where(id => !visible.Contains(id)).ToArray())
        {
            overlay.Children.Remove(pane.Drawings[id]);
            pane.Drawings.Remove(id);
        }
    }

    private bool HitWorksheetDrawing(CellGrid grid, Point point)
    {
        if (grid.SheetLayout is not { } layout || ActiveSheet is not { } sheet ||
            !grid.ContentViewport.Contains(point)) return false;
        var embedded = sheet.EmbeddedObjects.Where(item => item.CanDisplay &&
            grid.ProjectSheetBounds(layout.ChartBounds(item.Anchor!)).Contains(point)).MaxBy(item => item.DrawingOrder);
        foreach (var drawing in sheet.Drawings.Reverse().OrderByDescending(item => item.DrawingOrder))
        {
            if (embedded is not null && embedded.DrawingOrder >= drawing.DrawingOrder) break;
            var bounds = grid.ProjectSheetBounds(layout.ChartBounds(drawing.Anchor));
            if (bounds.IsEmpty || !WorksheetDrawings.Contains(drawing, new(bounds.X, bounds.Y, bounds.Width, bounds.Height), point.X, point.Y)) continue;
            _tools.Embedded.Close();
            _tools.Drawings.Select(drawing.Id);
            return true;
        }
        return embedded is not null && _tools.Embedded.Open(embedded.Id);
    }

    private sealed record DrawingEntry(Guid Id, string Label);

    private sealed class DrawingTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private ImmutableArray<DrawingEntry> _items = [];
        private WorksheetDrawing? _loaded;
        private bool _open, _switching;
        private int _selected = -1, _anchorMode = 1;
        private string _name = "", _text = "", _rotation = "0", _anchorCell = "", _crop = "", _link = "", _status = "";
        private bool _print = true;

        internal DrawingTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (IsOpen) { Reset(); owner.Activate(); }
                else { IsOpen = true; Refresh(); }
            }, () => owner.ActiveSheet is not null);
            AddShape = new(value => { if (value is string kind && Enum.TryParse<WorksheetDrawingKind>(kind, out var parsed)) Insert(parsed); }, _ => Writable);
            AddPicture = new(() => _ = PickPictureAsync(replace: false), () => Writable);
            ReplacePicture = new(() => _ = PickPictureAsync(replace: true), () => Writable && _loaded?.Kind == WorksheetDrawingKind.Picture);
            CopyPicture = new(CopyCurrentPicture, () => _loaded?.Picture is not null);
            CopyShape = new(CopyCurrentShape, () => _loaded is { Kind: not WorksheetDrawingKind.Picture });
            Save = new(Apply, () => Writable && _loaded is not null);
            Delete = new(() => { if (_loaded is { } item) Write(item.Id, null); }, () => Writable && _loaded is not null);
            MoveFront = new(() => ChangeLayer(front: true), () => Writable && _loaded is not null);
            MoveBack = new(() => ChangeLayer(front: false), () => Writable && _loaded is not null);
            UseSelection = new(() => AnchorCell = owner._grid?.Anchor.ToString() ?? "", () => Writable && _loaded is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand AddShape { get; }
        public WorksCommand AddPicture { get; }
        public WorksCommand ReplacePicture { get; }
        public WorksCommand CopyPicture { get; }
        public WorksCommand CopyShape { get; }
        public WorksCommand Save { get; }
        public WorksCommand Delete { get; }
        public WorksCommand MoveFront { get; }
        public WorksCommand MoveBack { get; }
        public WorksCommand UseSelection { get; }
        public bool IsOpen
        {
            get => _open;
            private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); }
        }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility EditingVisibility => UiState.Visible(_loaded is not null);
        public Visibility PictureVisibility => UiState.Visible(_loaded?.Kind == WorksheetDrawingKind.Picture);
        public Visibility ShapeVisibility => UiState.Visible(_loaded is { Kind: not WorksheetDrawingKind.Picture });
        public Visibility TextVisibility => UiState.Visible(_loaded?.Kind is WorksheetDrawingKind.TextBox or WorksheetDrawingKind.Rectangle or WorksheetDrawingKind.Ellipse);
        public Visibility CellAnchorVisibility => UiState.Visible(AnchorMode != 2);
        public ImmutableArray<DrawingEntry> Items { get => _items; private set => Set(ref _items, value); }
        public string Name { get => _name; set => Set(ref _name, value); }
        public string Text { get => _text; set => Set(ref _text, value); }
        public string Rotation { get => _rotation; set => Set(ref _rotation, value); }
        public int AnchorMode { get => _anchorMode; set { if (Set(ref _anchorMode, value)) Notify(nameof(CellAnchorVisibility)); } }
        public string AnchorCell { get => _anchorCell; set => Set(ref _anchorCell, value); }
        public string Crop { get => _crop; set => Set(ref _crop, value); }
        public string Link { get => _link; set => Set(ref _link, value); }
        public bool Print { get => _print; set => Set(ref _print, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        private bool Writable => _owner.CanEdit && _owner.ActiveSheet is { Protection: null };
        internal Guid? SelectedId => _loaded?.Id;

        public int Selected
        {
            get => _selected;
            set
            {
                if (_switching || !Set(ref _selected, value)) return;
                Load(value >= 0 && value < Items.Length
                    ? _owner.ActiveSheet?.Drawings.FirstOrDefault(item => item.Id == Items[value].Id) : null);
            }
        }

        internal void Select(Guid id)
        {
            if (!IsOpen) IsOpen = true;
            Refresh(id);
        }

        internal void Reset()
        {
            IsOpen = false;
            Load(null);
            Refresh();
        }

        internal void Refresh(Guid? select = null)
        {
            var sheet = _owner.ActiveSheet;
            select ??= SelectedId;
            var items = ItemsFor(sheet);
            _switching = true;
            try
            {
                bool itemsChanged = !Items.SequenceEqual(items);
                if (itemsChanged) Items = items;
                int position = -1;
                for (int index = 0; index < Items.Length; index++)
                    if (Items[index].Id == select) { position = index; break; }
                if (position != _selected || itemsChanged) { _selected = position; Notify(nameof(Selected)); }
            }
            finally { _switching = false; }
            var model = sheet?.Drawings.FirstOrDefault(item => item.Id == select);
            if (model != _loaded) Load(model);
            Requery();

            static ImmutableArray<DrawingEntry> ItemsFor(Worksheet? value) => value is null ? [] :
                [.. value.Drawings.OrderByDescending(item => item.DrawingOrder).Select(item => new DrawingEntry(item.Id, item.Name))];
        }

        private void Load(WorksheetDrawing? drawing)
        {
            _loaded = drawing;
            Name = drawing?.Name ?? "";
            Text = drawing?.Text ?? "";
            Rotation = Number(drawing?.Rotation ?? 0);
            Link = drawing?.Hyperlink ?? "";
            Print = drawing?.PrintWithSheet ?? true;
            AnchorMode = drawing?.Anchor is { } anchor ? anchor.Absolute is not null || anchor.To is not null &&
                anchor.Behavior == WorksheetChartAnchorBehavior.Fixed ? 2 : anchor.To is not null &&
                    anchor.Behavior == WorksheetChartAnchorBehavior.MoveAndResize ? 0 : 1 : 1;
            AnchorCell = drawing?.Anchor.From.Cell.ToString() ?? "";
            Crop = drawing?.Crop is { } crop ? string.Join("; ", Number(crop.Left * 100), Number(crop.Top * 100),
                Number(crop.Right * 100), Number(crop.Bottom * 100)) : "";
            Status = "";
            Notify(nameof(EditingVisibility)); Notify(nameof(PictureVisibility)); Notify(nameof(ShapeVisibility)); Notify(nameof(TextVisibility));
            Requery();
            _owner.RefreshChartOverlay();
        }

        private void Requery()
        {
            foreach (var command in new[] { Toggle, AddShape, AddPicture, ReplacePicture, CopyPicture, CopyShape, Save, Delete, MoveFront, MoveBack, UseSelection })
                command.Requery();
        }

        private void CopyCurrentShape()
        {
            _owner.CommitPendingInput();
            if (_loaded is not { Kind: not WorksheetDrawingKind.Picture } shape || _owner.ActiveSheet is not { } sheet ||
                _owner._calculation is not { } calculation) return;
            try
            {
                WorksClipboardHost.CopyShape(ExcelSdk.CopyShape(calculation, sheet.Id, shape.Id));
                Status = "已复制工作表图形。";
            }
            catch (Exception error) when (error is not OutOfMemoryException) { Status = error.Message; }
        }

        private void CopyCurrentPicture()
        {
            if (_loaded is not { Picture: { } picture } item) return;
            try
            {
                WorksClipboardHost.CopyImage(new(picture, item.AlternateText ?? "", item.Crop, item.Rotation % 360));
                Status = "已复制工作表图片。";
            }
            catch (Exception error) when (error is not OutOfMemoryException) { Status = error.Message; }
        }

        private void Insert(WorksheetDrawingKind kind, RasterAsset? image = null)
        {
            if (!Writable || _owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            _owner.CommitPendingInput();
            var id = Guid.NewGuid();
            string name = kind switch
            {
                WorksheetDrawingKind.Picture => "图片", WorksheetDrawingKind.Rectangle => "矩形",
                WorksheetDrawingKind.Ellipse => "椭圆", WorksheetDrawingKind.Line => "连接线", _ => "文本框"
            };
            double scale = image is null ? 1 : Math.Min(1, Math.Min(260d / image.PixelWidth, 150d / image.PixelHeight));
            double width = image is null ? 210 : Math.Max(18, image.PixelWidth * scale);
            double height = image is null ? kind == WorksheetDrawingKind.Line ? 80 : 100 : Math.Max(18, image.PixelHeight * scale);
            var anchor = new WorksheetChartAnchor(new(grid.Anchor), Width: Emu(width), Height: Emu(height));
            var drawing = new WorksheetDrawing(id, name + " " + (sheet.Drawings.Length + 1), kind, anchor)
            {
                Picture = image, Text = kind == WorksheetDrawingKind.TextBox ? "输入文本" : "",
                Fill = kind is WorksheetDrawingKind.Rectangle or WorksheetDrawingKind.Ellipse ? 0xFFDBEDE5u : null,
                Stroke = kind != WorksheetDrawingKind.Picture ? 0xFF236349u : null, DrawingOrder = Layer(sheet, front: true)
            };
            Write(id, drawing);
        }

        private async Task PickPictureAsync(bool replace)
        {
            if (!Writable || _owner.ActiveSheet is not { } sheet || _owner.Session is not { } session ||
                Window.GetWindow(_owner) is not { } window) return;
            var prior = _loaded;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = replace ? "替换工作表图片" : "插入工作表图片",
                Filter = "PNG 或 JPEG 图片|*.png;*.jpg;*.jpeg" };
            if (dialog.ShowDialog(window) != true) return;
            try
            {
                var image = await RasterAsset.OpenAsync(dialog.FileName);
                if (!Writable || _owner.ActiveSheet?.Id != sheet.Id || _owner.Session != session) return;
                if (!replace) Insert(WorksheetDrawingKind.Picture, image);
                else if (prior is not null && _loaded == prior) Write(prior.Id, prior with { Picture = image });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
            {
                Status = "无法打开图片。请选择有效的 PNG 或 JPEG。";
            }
        }

        private void Apply()
        {
            if (_loaded is not { } prior || _owner.ActiveSheet is not { } sheet) return;
            if (!double.TryParse(Rotation, NumberStyles.Float, CultureInfo.InvariantCulture, out double angle) || angle is not (>= -360 and <= 360))
            { Status = "旋转角度应在 -360 到 360 度之间。"; return; }
            if (!TryCrop(out var crop)) { Status = "请输入左、上、右、下四边的裁剪百分比，每边用分号分隔。"; return; }
            var layout = new WorksheetGridLayout(sheet);
            var target = AnchorMode switch
            {
                0 => WorksheetChartAnchorKind.TwoCell, 2 => WorksheetChartAnchorKind.Absolute, _ => WorksheetChartAnchorKind.OneCell
            };
            var anchor = layout.ConvertAnchor(prior.Anchor, target);
            if (target != WorksheetChartAnchorKind.Absolute)
            {
                if (!CellAddress.TryParse(AnchorCell, out var cell)) { Status = "请输入有效的单元格锚点。"; return; }
                if (cell != anchor.From.Cell)
                {
                    var bounds = layout.ChartBounds(anchor);
                    var moved = new WorksheetChartAnchor(new(cell, anchor.From.ColumnOffset, anchor.From.RowOffset), Width: Emu(bounds.Width), Height: Emu(bounds.Height));
                    anchor = layout.ConvertAnchor(moved, target);
                }
                if (target == WorksheetChartAnchorKind.TwoCell) anchor = anchor with { Behavior = WorksheetChartAnchorBehavior.MoveAndResize };
            }
            Write(prior.Id, prior with { Name = Name.Trim(), Text = Text, Rotation = angle, Anchor = anchor,
                Crop = crop, Hyperlink = Link.Trim() is { Length: > 0 } url ? url : null, PrintWithSheet = Print });
        }

        private bool TryCrop(out ImageCrop? crop)
        {
            crop = null;
            if (_loaded?.Picture is null || string.IsNullOrWhiteSpace(Crop)) return true;
            var values = Crop.Split(';', StringSplitOptions.TrimEntries);
            if (values.Length != 4) return false;
            var parsed = new double[4];
            for (int index = 0; index < values.Length; index++)
                if (!double.TryParse(values[index], NumberStyles.Float, CultureInfo.InvariantCulture, out parsed[index])) return false;
            crop = new(parsed[0] / 100, parsed[1] / 100, parsed[2] / 100, parsed[3] / 100);
            return crop.IsValid;
        }

        private void ChangeLayer(bool front)
        {
            if (_loaded is { } current && _owner.ActiveSheet is { } sheet)
                Write(current.Id, current with { DrawingOrder = Layer(sheet, front) });
        }

        private static int Layer(Worksheet sheet, bool front)
        {
            var orders = sheet.Drawings.Select(item => item.DrawingOrder).Concat(sheet.Charts.Select(item => item.DrawingOrder))
                .Concat(sheet.DrawingPassthrough.Select(item => item.DrawingOrder)).DefaultIfEmpty(0);
            return front ? orders.Max() + 1 : orders.Min() - 1;
        }

        private void Write(Guid id, WorksheetDrawing? model)
        {
            if (!Writable || _owner.ActiveSheet is not { } sheet ||
                !_owner.Execute(new SetWorksheetDrawing(sheet.Id, id, model))) return;
            Refresh(model?.Id);
            Status = model is null ? "已删除绘图。" : "已保存绘图。";
        }

        private static long Emu(double value) => (long)Math.Round(Math.Max(0, value) * WorksheetGridLayout.EmusPerPixel);
        private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
    }
}
