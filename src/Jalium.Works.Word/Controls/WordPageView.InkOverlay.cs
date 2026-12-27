using Jalium.UI;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordPageView
{
    private sealed partial class InkTools
    {
        private Geometry? LiveStroke()
        {
            if (_samples.Count == 0 || Layout is null) return null;
            // Bound feedback work for long signatures, never resample what goes into the document.
            int stride = (_samples.Count + 1023) / 1024;
            var trace = new TextInkTrace([.. _samples.Where((_, i) => i % stride == 0 || i == _samples.Count - 1)]);
            double width = Widths[_width];
            var frame = TextInk.OriginalBounds(trace, width);
            var node = new TextFigureNode(Guid.Empty, TextFigureKind.Ink, frame, StrokeWidth: width) { Ink = trace };
            var path = TextInk.Outline(node);
            var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var writer = geometry.Open())
            {
                writer.BeginFigure(Position(0), true, true);
                for (int i = 1; i < path.Length; i++) writer.LineTo(Position(i), true, false);
            }
            return geometry;
            Point Position(int i) => new((path[i].X + frame.X) * ScaleX, (path[i].Y + frame.Y) * ScaleY);
        }

        private void DrawLive()
        {
            var stroke = LiveStroke();
            if (_pending.Count == 0) { LiveGeometry = stroke; return; }
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var shape in _pending) group.Children.Add(shape);
            if (stroke is not null) group.Children.Add(stroke);
            LiveGeometry = group;
        }

        private void DrawSelection()
        {
            if (Layout is null || _gesture != InkMode.Erase && !Selecting)
            {
                SelectionOutline = null;
                return;
            }
            var group = new GeometryGroup();
            bool moving = _gesture == InkMode.Select && !_box;
            double dx = moving ? _last.X - _start.X : 0, dy = moving ? _last.Y - _start.Y : 0;
            foreach (var placed in Placed)
            {
                if (_gesture == InkMode.Erase ? !_erase.Contains(placed.Figure.Root.Id) : !_selection.Contains(placed.Figure.Root.Id)) continue;
                var b = placed.Bounds;
                group.Children.Add(new RectangleGeometry(new Rect((b.X + dx) * ScaleX - 4, (b.Y + dy) * ScaleY - 4,
                    b.Width * ScaleX + 8, b.Height * ScaleY + 8)));
            }
            if (_box)
            {
                var area = Box();
                group.Children.Add(new RectangleGeometry(new Rect(area.X * ScaleX, area.Y * ScaleY, area.Width * ScaleX, area.Height * ScaleY)));
            }
            SelectionOutline = group.Children.Count == 0 ? null : group;
        }

        internal bool KeyDown(KeyEventArgs e)
        {
            if (_owner._pageInput?.IsKeyboardFocusWithin == true) return false;
            if (_field?.IsKeyboardFocusWithin == true)
            {
                if (e.Key == Key.Escape) _owner.Focus();
                else if (e.Key == Key.Enter && e.IsControlDown) Submit((e.KeyboardModifiers & ModifierKeys.Shift) != 0);
                else return false;
                return true;
            }
            if (e.Key == Key.I && e.IsControlDown && (e.KeyboardModifiers & ModifierKeys.Shift) != 0 && Toggle.CanExecute(null))
            {
                Toggle.Execute(null);
                return true;
            }
            if (!Open) return false;
            double distance = (e.KeyboardModifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
            switch (e.Key)
            {
                case Key.Escape:
                    if (_gesture != InkMode.Off) CancelGesture();
                    else if (!_selection.IsEmpty) Select([]);
                    else { SetMode(InkMode.Off); _owner.Focus(); }
                    break;
                case Key.Z when e.IsControlDown: History((e.KeyboardModifiers & ModifierKeys.Shift) != 0); break;
                case Key.Y when e.IsControlDown: History(true); break;
                case Key.A when e.IsControlDown: SetMode(InkMode.Select); SelectAll.Execute(null); break;
                case Key.Delete when ReadySelection: EraseSelection(); break;
                case Key.Left when ReadySelection: Transform(-distance, 0); break;
                case Key.Right when ReadySelection: Transform(distance, 0); break;
                case Key.Up when ReadySelection: Transform(0, -distance); break;
                case Key.Down when ReadySelection: Transform(0, distance); break;
                default: return false;
            }
            return true;
        }
    }
}
