using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Word;

public sealed partial class WordPageView
{
    private sealed partial class InkTools
    {
        private Border? _target;
        private TextBox? _field;
        private readonly List<TextInkPoint> _samples = [];
        private readonly HashSet<Guid> _erase = [];
        private readonly Dictionary<uint, Point> _touches = [];
        private readonly List<Geometry> _pending = [];
        private Geometry? _liveGeometry, _selectionOutline;
        private Brush? _brush;
        private InkMode _gesture;
        private Point _start, _last;
        private bool _box, _extend, _allowAppend;
        private uint? _penId;
        private long _blockMouseUntil, _began;
        private ulong _firstPacket;
        private double _touchDistance, _touchZoom;
        private double ScaleX => Layout is { } layout ? _owner._tools.PageWidth / layout.Bounds.Width : 1;
        private double ScaleY => Layout is { } layout ? _owner._tools.PageHeight / layout.Bounds.Height : 1;
        public Geometry? LiveGeometry { get => _liveGeometry; private set => Set(ref _liveGeometry, value); }
        public Geometry? SelectionOutline { get => _selectionOutline; private set => Set(ref _selectionOutline, value); }
        public Brush? LiveBrush { get => _brush; private set => Set(ref _brush, value); }

        internal void Bind()
        {
            _field = _owner.GetTemplateChild("PART_InkText") as TextBox;
            _target = _owner.GetTemplateChild("PART_InkTarget") as Border;
            if (_target is not { } target) return;
            target.MouseLeftButtonDown += OnMouseDown;
            target.MouseMove += OnMouseMove;
            target.MouseLeftButtonUp += OnMouseUp;
            target.LostMouseCapture += OnCaptureLost;
            target.LostStylusCapture += OnStylusLost;
            target.PreviewPointerDown += OnPointerDown;
            target.PreviewPointerMove += OnPointerMove;
            target.PreviewPointerUp += OnPointerUp;
            target.PreviewPointerCancel += OnPointerCancel;
            Refresh();
        }

        internal void Unbind()
        {
            if (_target is not { } target) return;
            CancelGesture();
            _touches.Clear();
            target.MouseLeftButtonDown -= OnMouseDown;
            target.MouseMove -= OnMouseMove;
            target.MouseLeftButtonUp -= OnMouseUp;
            target.LostMouseCapture -= OnCaptureLost;
            target.LostStylusCapture -= OnStylusLost;
            target.PreviewPointerDown -= OnPointerDown;
            target.PreviewPointerMove -= OnPointerMove;
            target.PreviewPointerUp -= OnPointerUp;
            target.PreviewPointerCancel -= OnPointerCancel;
            _field = null;
            _target = null;
        }

        internal void Dispose()
        {
            Unbind();
            _recognition.Dispose();
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!Open || _target is null) return;
            e.Handled = true;
            if (_penId is not null || Environment.TickCount64 < _blockMouseUntil) return;
            Begin(e.GetPosition(_target), e.KeyboardModifiers, false, .5f, 0, 0);
            if (_gesture != InkMode.Off) _target.CaptureMouse();
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_gesture == InkMode.Off || _penId is not null || _target is null) return;
            e.Handled = true;
            if (e.LeftButton != MouseButtonState.Pressed) { CancelGesture(); return; }
            Move(e.GetPosition(_target), .5f, 0, 0);
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_gesture == InkMode.Off || _penId is not null || _target is null) return;
            e.Handled = true;
            Move(e.GetPosition(_target), .5f, 0, 0);
            Finish();
        }

        private void OnCaptureLost(object sender, MouseEventArgs e)
        {
            if (_gesture != InkMode.Off && _penId is null) CancelGesture();
        }

        private void OnStylusLost(object sender, StylusEventArgs e)
        {
            if (_penId.HasValue) CancelGesture();
        }

        private void OnPointerDown(object sender, RoutedEventArgs args)
        {
            if (!Open || args is not PointerEventArgs e || e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) return;
            args.Handled = true;
            _blockMouseUntil = Environment.TickCount64 + 450;
            var point = e.GetCurrentPoint(_target);
            if (point.PointerDeviceType == PointerDeviceType.Touch)
            {
                if (_gesture != InkMode.Off || _penId is not null || _touches.Count >= 2 ||
                    point.Properties.ContactRect is { Width: > 52 } or { Height: > 52 }) return;
                _touches[point.PointerId] = e.Pointer.Position;
                if (_touches.Count == 2)
                {
                    _touchDistance = TouchDistance();
                    _touchZoom = _owner.DisplayedZoom;
                }
                return;
            }
            if (point.Properties.IsPredicted || _penId is not null) return;
            _touches.Clear();
            CancelGesture();
            var p = point.Properties;
            Begin(point.Position, e.KeyModifiers, p.IsEraser || p.IsInverted, p.Pressure, p.XTilt, p.YTilt, point.Timestamp);
            if (_gesture != InkMode.Off)
            {
                _penId = point.PointerId;
                _target?.CaptureStylus();
            }
        }

        private void OnPointerMove(object sender, RoutedEventArgs args)
        {
            if (!Open || args is not PointerEventArgs e || e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) return;
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
            {
                args.Handled = true;
                MoveTouch(e.Pointer);
                return;
            }
            if (e.Pointer.PointerId != _penId) return;
            args.Handled = true;
            foreach (var point in e.GetIntermediatePoints(_target))
            {
                if (point.Properties.IsPredicted) continue;
                Move(point.Position, point.Properties.Pressure, point.Properties.XTilt, point.Properties.YTilt, point.Timestamp);
            }
        }

        private void MoveTouch(PointerPoint point)
        {
            if (!_touches.TryGetValue(point.PointerId, out var last) || _penId is not null || _gesture != InkMode.Off) return;
            _touches[point.PointerId] = point.Position;
            if (_touches.Count == 1 && _owner._scroll is { } scroll)
            {
                scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset + last.X - point.Position.X);
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset + last.Y - point.Position.Y);
            }
            else if (_touches.Count == 2 && _touchDistance > 12 && Host is { } editor)
            {
                double zoom = Math.Clamp(_touchZoom * TouchDistance() / _touchDistance, .5, 2);
                if (Math.Abs(editor.Zoom - zoom) < .01) return;
                editor.FitPageWidth = false;
                editor.Zoom = zoom;
            }
        }

        private double TouchDistance()
        {
            var a = _touches.Values.First();
            var b = _touches.Values.Last();
            return double.Hypot(a.X - b.X, a.Y - b.Y);
        }

        private void OnPointerUp(object sender, RoutedEventArgs args)
        {
            if (!Open || args is not PointerEventArgs e || e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) return;
            _blockMouseUntil = Environment.TickCount64 + 450;
            args.Handled = true;
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) { _touches.Remove(e.Pointer.PointerId); return; }
            if (e.Pointer.PointerId != _penId) return;
            var point = e.GetCurrentPoint(_target);
            if (!point.Properties.IsPredicted) Move(point.Position, point.Properties.Pressure, point.Properties.XTilt, point.Properties.YTilt, point.Timestamp);
            Finish();
        }

        private void OnPointerCancel(object sender, RoutedEventArgs args)
        {
            if (args is not PointerEventArgs e) return;
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) _touches.Remove(e.Pointer.PointerId);
            else if (_penId == e.Pointer.PointerId) CancelGesture();
        }

        private Point FromDisplay(Point p) => new(Math.Clamp(p.X / ScaleX, 0, Layout!.Bounds.Width),
            Math.Clamp(p.Y / ScaleY, 0, Layout.Bounds.Height));

        private void Begin(Point position, ModifierKeys modifiers, bool eraser, float pressure, float tiltX, float tiltY, ulong timestamp = 0)
        {
            if (!Editable || Layout is null || (!Ready && !(_allowAppend && Drawing && !eraser)) ||
                !double.IsFinite(position.X) || !double.IsFinite(position.Y) || ScaleX <= 0 || ScaleY <= 0) return;
            _owner.Focus();
            _gesture = eraser ? InkMode.Erase : _mode;
            _extend = (modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0;
            _box = false;
            _began = Environment.TickCount64;
            _firstPacket = timestamp;
            _start = _last = FromDisplay(position);
            Message = "";
            if (_gesture == InkMode.Pen)
            {
                if (Layout.InkAnchorParagraphId is null)
                {
                    Message = "本页没有可用的正文锚点，请在本页添加段落后书写。";
                    _gesture = InkMode.Off;
                    return;
                }
                uint rgb = uint.Parse(Colors[_color].AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                LiveBrush = new SolidColorBrush(Jalium.UI.Media.Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            }
            if (_gesture == InkMode.Select)
            {
                Guid? hit = Layout.HitTestInk(_start.X, _start.Y, Math.Min(96, 5 / ScaleX));
                if (hit is { } id)
                {
                    if (!_selection.Contains(id)) Select(_extend ? _selection.Add(id) : [id]);
                    else if (_extend) { Select(_selection.Remove(id)); _gesture = InkMode.Off; }
                }
                else
                {
                    _box = true;
                    if (!_extend) Select([]);
                }
            }
            Move(position, pressure, tiltX, tiltY, timestamp);
        }

        private void Move(Point position, float pressure, float tiltX, float tiltY, ulong timestamp = 0)
        {
            if (_gesture == InkMode.Off || Layout is null || !double.IsFinite(position.X) || !double.IsFinite(position.Y)) return;
            var next = FromDisplay(position);
            switch (_gesture)
            {
                case InkMode.Pen:
                    if (_samples.Count >= TextInk.MaximumSamplesPerStroke)
                    {
                        CancelGesture();
                        Message = "单笔超出采样上限，请分笔书写。";
                        return;
                    }
                    int elapsed = _firstPacket > 0 && timestamp >= _firstPacket
                        ? (int)Math.Min(timestamp - _firstPacket, int.MaxValue)
                        : (int)Math.Clamp(Environment.TickCount64 - _began, 0, int.MaxValue);
                    var point = new TextInkPoint(next.X, next.Y, float.IsFinite(pressure) ? Math.Clamp(pressure, 0, 1) : .5f,
                        Tilt(tiltX), Tilt(tiltY), _samples.Count == 0 ? 0 : Math.Max(elapsed, _samples[^1].Milliseconds));
                    if (_samples.Count != 0 && (point == _samples[^1] ||
                        _penId is null && timestamp == 0 && point with { Milliseconds = 0 } == _samples[^1] with { Milliseconds = 0 })) return;
                    _samples.Add(point);
                    DrawLive();
                    break;
                case InkMode.Erase:
                    double length = double.Hypot(next.X - _last.X, next.Y - _last.Y);
                    double radius = Math.Clamp(7 / ScaleX, 1.5, 48);
                    int steps = Math.Clamp((int)Math.Ceiling(length / radius), 1, 1024);
                    for (int i = 1; i <= steps; i++)
                    {
                        double t = (double)i / steps;
                        if (Layout.HitTestInk(_last.X + t * (next.X - _last.X), _last.Y + t * (next.Y - _last.Y), radius) is { } id)
                            _erase.Add(id);
                    }
                    DrawSelection();
                    break;
                case InkMode.Select:
                    _last = next;
                    DrawSelection();
                    break;
            }
            _last = next;
            static float Tilt(float angle) => float.IsFinite(angle) ? Math.Clamp(angle, -90, 90) : 0;
        }

        private void Finish()
        {
            var mode = _gesture;
            _gesture = InkMode.Off;
            Release();
            if (mode == InkMode.Pen && _samples.Count > 0 && Layout?.InkAnchorParagraphId is { } anchor)
            {
                var samples = _samples.ToImmutableArray();
                var source = Source;
                Commit(snapshot => [new SetTextFigure(WordInkEdits.NewFigure(snapshot, anchor, samples, Colors[_color], Widths[_width]))],
                    append: true);
                if (!ReferenceEquals(source, Source) && LiveStroke() is { } finished) _pending.Add(finished);
            }
            else if (mode == InkMode.Erase && _erase.Count != 0)
            {
                int count = _erase.Count;
                Commit(snapshot => WordInkEdits.Erase(snapshot, [.. _erase]), $"已擦除 {count} 笔");
            }
            else if (mode == InkMode.Select && Ready)
            {
                if (_box)
                {
                    var area = Box();
                    var ids = Placed.Where(item => Intersects(item.Bounds, area)).Select(item => item.Figure.Root.Id);
                    Select(_extend ? _selection.Concat(ids) : ids);
                }
                else if (double.Hypot(_last.X - _start.X, _last.Y - _start.Y) * ScaleX >= 3)
                    Transform(_last.X - _start.X, _last.Y - _start.Y);
            }
            CancelGesture();
        }

        private void Release()
        {
            if (_penId.HasValue)
            {
                _penId = null;
                _target?.ReleaseStylusCapture();
            }
            if (_target?.IsMouseCaptured == true) _target.ReleaseMouseCapture();
        }

        private void CancelGesture()
        {
            _gesture = InkMode.Off;
            _samples.Clear();
            _erase.Clear();
            _box = false;
            Release();
            DrawLive();
            DrawSelection();
        }

        private static bool Intersects(LogicalBounds bounds, LogicalBounds box) => box.Width > 0 && box.Height > 0 &&
            bounds.X <= box.X + box.Width && bounds.Y <= box.Y + box.Height &&
            bounds.X + bounds.Width >= box.X && bounds.Y + bounds.Height >= box.Y;

        private LogicalBounds Box() => new(Math.Min(_start.X, _last.X), Math.Min(_start.Y, _last.Y),
            Math.Abs(_last.X - _start.X), Math.Abs(_last.Y - _start.Y));
    }
}
