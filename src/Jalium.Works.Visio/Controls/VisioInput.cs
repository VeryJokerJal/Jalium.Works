using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Visio;

public sealed partial class VisioWorkspace
{
    private sealed class Drag(Point start, long revision, double zoom, DiagramMaster master, DiagramFigure? figure)
    {
        internal Point Start { get; } = start;
        internal long Revision { get; } = revision;
        internal double Zoom { get; } = zoom;
        internal DiagramMaster Master { get; } = master;
        internal DiagramFigure? Figure { get; } = figure;
        internal DiagramBounds? Allowed { get; set; }
        internal bool Active { get; set; }
    }

    private Drag? drag;
    private Window? dragWindow;

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (e.Handled || paper is null || !view.Editable || Session is null) return;
        CancelDrag();
        var point = e.GetPosition(paper);
        for (var v = e.OriginalSource as Visual; v is not null && v != this; v = VisualTreeHelper.GetParent(v) as Visual)
        {
            if (v is WorkButton { DataContext: PaletteItem item })
            {
                drag = new(point, Session.Current.Revision, view.Factor, item.Master, null);
                return;
            }
            if (v is WorkButton { DataContext: DrawingItem { Figure: { } f } node })
            {
                if (!view.Connecting && !node.Locked && e.ClickCount == 2)
                {
                    view.Select(f.Shape.Id);
                    EditLabel();
                    e.Handled = true;
                    return;
                }
                if (!view.Connecting && !node.Locked)
                    drag = new(point, Session.Current.Revision, view.Factor, f.Master, f);
                return;
            }
            if (v == paper)
            {
                paper.Focus();
                view.PickAt(new(point.X / view.Factor, point.Y / view.Factor));
                e.Handled = true;
                return;
            }
        }
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (drag is not { } move || paper is null) return;
        if (!view.Editable || move.Revision != Session?.Current.Revision || move.Zoom != view.Factor ||
            e.LeftButton != MouseButtonState.Pressed) { CancelDrag(); return; }
        var pos = e.GetPosition(paper);
        if (!move.Active)
        {
            if (Math.Abs(pos.X - move.Start.X) + Math.Abs(pos.Y - move.Start.Y) < 5) return;
            if (!CaptureMouse()) { CancelDrag(); return; }
            if (move != drag) { ReleaseMouseCapture(); return; }
            move.Active = true;
            dragWindow = Window.GetWindow(this);
            dragWindow?.AddHandler(PreviewKeyDownEvent, (KeyEventHandler)EscapeDrag, handledEventsToo: true);
        }
        var bounds = DropBounds(pos, move);
        view.Preview(bounds);
        e.Handled = true;
    }

    private DiagramBounds? DropBounds(Point p, Drag move)
    {
        if (paper is null || p.X < 0 || p.Y < 0 || p.X > paper.ActualWidth || p.Y > paper.ActualHeight ||
            Session?.Current.Revision != move.Revision || view.Factor != move.Zoom) return null;
        if (move.Figure is { } f)
        {
            var target = new DiagramPoint(f.Bounds.X + (p.X - move.Start.X) / move.Zoom, f.Bounds.Y + (p.Y - move.Start.Y) / move.Zoom);
            move.Allowed ??= VisioSdk.LaneArea(Session.Current, view.Scene!.Page)(f.Bounds);
            return VisioSdk.MoveBounds(f.Bounds, move.Allowed.Value, target, view.ShowGrid ? 8 : 0);
        }
        double width = move.Master.Width, height = move.Master.Height;
        if (width > view.Scene!.Page.Width || height > view.Scene.Page.Height) return null;
        double x = p.X / move.Zoom - width / 2, y = p.Y / move.Zoom - height / 2;
        if (view.ShowGrid) { x = Math.Round(x / 8) * 8; y = Math.Round(y / 8) * 8; }
        return new(Math.Clamp(x, 0, view.Scene.Page.Width - width), Math.Clamp(y, 0, view.Scene.Page.Height - height), width, height);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (drag is not { } move) return;
        if (!move.Active || paper is null) { drag = null; return; }
        var target = DropBounds(e.GetPosition(paper), move);
        CancelDrag();
        e.Handled = true;
        if (target is not { } b || !view.Editable) return;
        paper.Focus();
        if (move.Figure is { } figure) view.Move(figure.Shape.Id, b.X, b.Y, false);
        else view.Insert(move.Master, b.Center);
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        CancelDrag();
    }

    private void CancelDrag()
    {
        bool release = drag is { Active: true };
        drag = null;
        dragWindow?.RemoveHandler(PreviewKeyDownEvent, (KeyEventHandler)EscapeDrag);
        dragWindow = null;
        if (!release) return;
        view.Preview(null);
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void EscapeDrag(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || drag is not { Active: true }) return;
        e.Handled = true;
        CancelDrag();
        view.Message = "已取消拖动";
    }

    private void FocusPanel(string mode, bool open) => Dispatcher.BeginInvoke(() =>
    {
        if (disposed || !loaded || view.PanelOpen != open) return;
        UpdateLayout();
        var target = (mode, open) switch
        {
            ("Table", true) => "PART_TableKey",
            ("Indicator", true) => "PART_Low",
            ("Table" or "Indicator", false) => "PART_Data",
            ("Gallery", true) => "PART_BlankPage",
            ("Export", true) => "PART_SaveAs",
            (_, true) => "PART_ClosePanel",
            ("Gallery", _) => "PART_NewPage",
            ("Checks", _) => "PART_Check",
            ("Import", _) => "PART_OpenDrawing",
            _ => "PART_Export"
        };
        (GetTemplateChild(target) as FrameworkElement)?.Focus();
    });

    private void EditLabel()
    {
        if (!view.ShowInspector) view.Invoke("Inspector");
        if (view.IsData) view.ShowProperties(false);
        if (GetTemplateChild("PART_Label") is TextBox label) { label.Focus(); label.SelectAll(); }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        EscapeDrag(this, e);
        if (e.Handled || !view.Ready || drag is { Active: true } || InputMethod.IsComposing) return;
        if (view.PanelOpen)
        {
            if (e.Key == Key.Escape) { view.Invoke("Dismiss"); e.Handled = true; }
            else if (view.ImportPanel == Visibility.Visible && e.KeyboardModifiers == ModifierKeys.Alt && e.Key is Key.Left or Key.Right)
            {
                view.Invoke(e.Key == Key.Right ? "InspectNext" : "InspectPrior");
                e.Handled = true;
            }
            else if (e.KeyboardModifiers == ModifierKeys.Control && e.Key == Key.Enter)
            {
                if (view.TablePanel == Visibility.Visible) view.Invoke("Bind");
                if (view.IndicatorPanel == Visibility.Visible) view.Invoke("ApplyIndicator");
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Escape)
        {
            view.Escape();
            paper?.Focus();
            e.Handled = true;
            return;
        }
        if (e.KeyboardModifiers == (ModifierKeys.Control | ModifierKeys.Alt) && e.Key == Key.M)
        {
            if (!view.Dirty) view.Invoke("Comment");
            e.Handled = true;
            return;
        }
        if (e.KeyboardModifiers == ModifierKeys.Control && e.Key == Key.Enter && view.Dirty)
        {
            view.Invoke("Apply");
            e.Handled = true;
            return;
        }
        bool onPaper = paper?.IsKeyboardFocused == true;
        for (var v = e.OriginalSource as Visual; v is not null && v != this; v = VisualTreeHelper.GetParent(v) as Visual)
        {
            if (v is TextBox) return;
            if (v == paper) { onPaper = true; break; }
        }
        if (view.Dirty) return;
        if (e.KeyboardModifiers == ModifierKeys.Control && e.Key is Key.Z or Key.Y)
        {
            view.Invoke(e.Key == Key.Z ? "Undo" : "Redo");
            e.Handled = true;
        }
        else if (onPaper && e.KeyboardModifiers == ModifierKeys.None && e.Key == Key.F2)
        {
            EditLabel();
            e.Handled = true;
        }
        else if (onPaper && view.HandleKey(e.Key, e.KeyboardModifiers))
        {
            e.Handled = true;
            paper?.Focus();
        }
    }

    private sealed partial class View
    {
        private DiagramBounds? drop;
        public Visibility Ghost => UiState.Visible(drop is not null);
        public double GhostLeft => (drop?.X ?? 0) * zoom;
        public double GhostTop => (drop?.Y ?? 0) * zoom;
        public double GhostWidth => (drop?.Width ?? 0) * zoom;
        public double GhostHeight => (drop?.Height ?? 0) * zoom;

        internal void Preview(DiagramBounds? bounds)
        {
            if (drop == bounds) return;
            drop = bounds;
            Changed(nameof(Ghost), nameof(GhostLeft), nameof(GhostTop), nameof(GhostWidth), nameof(GhostHeight));
        }

        internal void Escape()
        {
            if (Dirty || reply is not null) Invoke("Cancel");
            else if (mode.Length != 0 || Connecting || placingBend) { ResetTool(); Message = "已取消操作"; }
            else if (reviewing) OpenReview(false);
            else Select(null);
        }

        internal bool HandleKey(Key key, ModifierKeys keys)
        {
            if (keys == ModifierKeys.None && key == Key.Delete && CanDelete) { Invoke("Delete"); return true; }
            if (keys == ModifierKeys.Control && key == Key.D && Figure is not null) { Invoke("Duplicate"); return true; }
            if (keys is not (ModifierKeys.None or ModifierKeys.Shift)) return false;
            if (key == Key.F6) { StepSelection(keys == ModifierKeys.Shift ? -1 : 1); return true; }
            if (Figure is not { } f || Locked || key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return false;
            double delta = keys == ModifierKeys.Shift ? 8 : 1;
            Move(f.Shape.Id, f.Bounds.X + (key == Key.Left ? -delta : key == Key.Right ? delta : 0),
                f.Bounds.Y + (key == Key.Up ? -delta : key == Key.Down ? delta : 0), false);
            return true;
        }
    }
}
