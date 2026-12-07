using System.Runtime.InteropServices;
using Jalium.UI;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private const uint RootAncestor = 2;

    internal sealed class TabDropHitTest(IReadOnlyList<WorkspaceModel> windows) : IDisposable
    {
        private nint _display;
        private nuint _root;
        private bool _checkedX11;
        private bool _hasX11Compositor;

        internal bool SupportsFloatingPreview => OperatingSystem.IsWindows() || _hasX11Compositor;

        internal WorksWindow? FindWindow(WorksWindow source, Point position, out Point local)
        {
            local = position;
            if (OperatingSystem.IsWindows())
            {
                var screen = source.PointToScreen(position);
                var hit = WindowFromPoint(new ScreenPoint { X = (int)screen.X, Y = (int)screen.Y });
                nint handle = hit == 0 ? 0 : GetAncestor(hit, RootAncestor);
                if (handle == 0) return null;
                if (handle == source.Handle) return source;
                foreach (var workspace in windows)
                {
                    var window = workspace.Window;
                    if (window.Handle != handle) continue;
                    local = window.PointFromScreen(screen);
                    return window;
                }
                return null;
            }
            if (OperatingSystem.IsLinux())
                return FindX11Window(source, position, out local);

            return source;
        }

        private WorksWindow? FindX11Window(WorksWindow source, Point position, out Point local)
        {
            local = position;
            if (!_checkedX11)
            {
                _checkedX11 = true;
                if (GetPlatform() == LinuxX11 && (_display = XOpenDisplay(0)) != 0)
                {
                    _root = XDefaultRootWindow(_display);
                    // An ARGB popup needs a compositor to blend with other X11 windows.
                    var selection = XInternAtom(_display, $"_NET_WM_CM_S{XDefaultScreen(_display)}", onlyIfExists: 1);
                    _hasX11Compositor = selection != 0 && XGetSelectionOwner(_display, selection) != 0;
                }
            }
            // Wayland has no global window hit test. Keep using the source's local bounds there.
            if (_root == 0 || !((IWindowHost)source).TryGetClientOriginOnScreen(out var origin)) return source;

            var screen = new Point(origin.X + position.X * source.DpiScale, origin.Y + position.Y * source.DpiScale);
            if (XTranslateCoordinates(_display, _root, _root, (int)Math.Round(screen.X), (int)Math.Round(screen.Y),
                out _, out _, out nuint frame) == 0 || frame == 0) return null;
            if (IsInX11Frame((nuint)source.Handle, frame)) return source;

            foreach (var workspace in windows)
            {
                var window = workspace.Window;
                if (ReferenceEquals(window, source) || window.Handle == 0 || !window.IsVisible ||
                    !((IWindowHost)window).TryGetClientOriginOnScreen(out var targetOrigin))
                    continue;

                var point = new Point((screen.X - targetOrigin.X) / window.DpiScale, (screen.Y - targetOrigin.Y) / window.DpiScale);
                if (point.X < 0 || point.Y < 0 || point.X >= window.ActualWidth || point.Y >= window.ActualHeight ||
                    !IsInX11Frame((nuint)window.Handle, frame))
                    continue;
                local = point;
                return window;
            }
            return null;
        }

        private bool IsInX11Frame(nuint window, nuint frame)
        {
            // Reparenting window managers place the app window inside a top-level frame.
            while (window != frame && window != _root)
            {
                if (XQueryTree(_display, window, out _, out nuint parent, out nint children, out _) == 0) return false;
                if (children != 0) _ = XFree(children);
                if (parent == 0 || parent == window) return false;
                window = parent;
            }
            return window == frame;
        }

        public void Dispose()
        {
            if (_display == 0) return;
            _ = XCloseDisplay(_display);
            _display = 0;
            _root = 0;
        }
    }

    [LibraryImport("user32.dll")]
    private static partial nint WindowFromPoint(ScreenPoint point);

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint window, uint flags);

    [LibraryImport(X11Library)]
    private static partial nuint XDefaultRootWindow(nint display);

    [LibraryImport(X11Library)]
    private static partial int XDefaultScreen(nint display);

    [LibraryImport(X11Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nuint XInternAtom(nint display, string name, int onlyIfExists);

    [LibraryImport(X11Library)]
    private static partial nuint XGetSelectionOwner(nint display, nuint selection);

    [LibraryImport(X11Library)]
    private static partial int XTranslateCoordinates(nint display, nuint source, nuint target, int x, int y,
        out int targetX, out int targetY, out nuint child);

    [LibraryImport(X11Library)]
    private static partial int XQueryTree(nint display, nuint window, out nuint root, out nuint parent,
        out nint children, out uint childCount);

    [LibraryImport(X11Library)]
    private static partial int XFree(nint memory);
}
