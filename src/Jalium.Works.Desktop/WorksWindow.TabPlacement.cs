using System.Runtime.InteropServices;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    internal Point DetachedTabPreviewOrigin(Point pointer, double grabX, Size preview)
    {
        const double gap = 12;
        double scale = DpiScale;
        var position = new Point(pointer.X - grabX, pointer.Y + gap);
        Point screen;
        Rect workArea;
        if (OperatingSystem.IsWindows())
        {
            screen = PointToScreen(pointer);
            workArea = GetWindowsWorkArea(screen, scale);
        }
        else if (((IWindowHost)this).TryGetClientOriginOnScreen(out var origin))
        {
            screen = new Point(origin.X + pointer.X * scale, origin.Y + pointer.Y * scale);
            workArea = GetX11WorkArea(screen);
        }
        else
        {
            return position;
        }

        if (workArea.IsEmpty) return position;
        double left = Math.Clamp(screen.X - grabX * scale, workArea.Left,
            Math.Max(workArea.Left, workArea.Right - preview.Width * scale));
        double height = preview.Height * scale;
        double below = screen.Y + gap * scale;
        double top = below + height <= workArea.Bottom ? below : screen.Y - gap * scale - height;
        top = Math.Clamp(top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height));
        return new Point(pointer.X + (left - screen.X) / scale, pointer.Y + (top - screen.Y) / scale);
    }

    internal void PlaceDetachedWindow(WorksWindow source, Point? windowPosition, Point? grabOffset = null)
    {
        var drop = windowPosition ?? new Point(185, 78);
        var offset = grabOffset ?? new Point(108, 35);
        var minimum = new Size(MinWidth, MinHeight);
        var preferred = new Size(Math.Max(MinWidth, Math.Min(1160, source.ActualWidth * .86)),
            Math.Max(MinHeight, Math.Min(820, source.ActualHeight * .88)));

        if (OperatingSystem.IsWindows())
        {
            var anchor = source.PointToScreen(drop);
            uint dpi = GetDpiForSystem();
            double initialScale = dpi > 0 ? dpi / 96.0 : 1;
            var workArea = GetWindowsWorkArea(anchor, initialScale);
            PlaceWithin(workArea, anchor, preferred, minimum, initialScale, offset.X, offset.Y);
            SourceInitialized += CompleteDetachedPlacement;
            return;

            void CompleteDetachedPlacement(object? sender, EventArgs args)
            {
                SourceInitialized -= CompleteDetachedPlacement;
                double scale = DpiScale > 0 ? DpiScale : initialScale;
                PlaceWithin(workArea, anchor, preferred, minimum, scale, offset.X, offset.Y, completeWindowsPlacement: true);
            }
        }

        if (OperatingSystem.IsLinux() && GetPlatform() == LinuxX11 &&
            ((IWindowHost)source).TryGetClientOriginOnScreen(out var origin))
        {
            var anchor = new Point(origin.X + drop.X * source.DpiScale, origin.Y + drop.Y * source.DpiScale);
            var workArea = GetX11WorkArea(anchor);
            double scale = GetPlatformDpiScale();
            if (!workArea.IsEmpty && scale > 0)
            {
                PlaceWithin(workArea, anchor, preferred, minimum, scale, offset.X, offset.Y);
                SourceInitialized += CompleteX11Placement;
                return;

                void CompleteX11Placement(object? sender, EventArgs args)
                {
                    SourceInitialized -= CompleteX11Placement;
                    // X11 creates the window at the system scale, then reports the scale at its actual monitor.
                    double windowScale = DpiScale > 0 ? DpiScale : scale;
                    PlaceWithin(workArea, anchor, preferred, minimum, windowScale, offset.X, offset.Y);
                    if (windowPosition.HasValue) MarkX11UserPosition();
                }
            }
        }

        // On Wayland the compositor places top-level windows.
        Width = preferred.Width;
        Height = preferred.Height;
    }

    private void MarkX11UserPosition()
    {
        if (Handle == 0) return;
        var display = XOpenDisplay(0);
        if (display == 0) return;
        try
        {
            // The window manager reads this hint on the first map. Preserve the toolkit's size hints.
            var window = (nuint)Handle;
            if (XGetWMNormalHints(display, window, out var hints, out _) == 0) hints = default;
            hints.Flags |= X11UserPosition;
            hints.X = (int)Math.Round(Left * DpiScale);
            hints.Y = (int)Math.Round(Top * DpiScale);
            XSetWMNormalHints(display, window, in hints);
        }
        finally { _ = XCloseDisplay(display); }
    }

    private const double TwipsPerDip = 15;

    internal WorkspaceWindowPlacement? CaptureWorkspacePlacement()
    {
        if (_readingWindowPlacement is { } previous && WindowState is (WindowState.FullScreen or WindowState.Minimized))
            return previous;
        if (Handle == 0) return null;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (WindowState == WindowState.Maximized && OperatingSystem.IsWindows() && TryGetWindowsRestoreBounds() is { } normal)
            bounds = normal;
        if (bounds.IsEmpty || !double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top) ||
            !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) || bounds.Width <= 0 || bounds.Height <= 0)
            return null;
        return new(bounds.Left * DpiScale, bounds.Top * DpiScale, bounds.Width, bounds.Height, WindowState == WindowState.Maximized);
    }

    internal void PlaceWorkspaceWindow(WorkspaceWindowPlacement saved)
    {
        if (!double.IsFinite(saved.ScreenLeft) || !double.IsFinite(saved.ScreenTop) || !double.IsFinite(saved.Width) ||
            !double.IsFinite(saved.Height) || saved.Width <= 0 || saved.Height <= 0)
            return;
        var anchor = new Point(Math.Clamp(saved.ScreenLeft, int.MinValue, int.MaxValue), Math.Clamp(saved.ScreenTop, int.MinValue, int.MaxValue));
        var preferred = new Size(saved.Width, saved.Height);
        var minimum = new Size(MinWidth, MinHeight);
        double scale = OperatingSystem.IsWindows() ? Math.Max(1, GetDpiForSystem() / 96.0) :
            OperatingSystem.IsLinux() ? GetPlatformDpiScale() : DpiScale;
        var workArea = OperatingSystem.IsWindows() ? GetWindowsWorkArea(anchor, scale) :
            OperatingSystem.IsLinux() && GetPlatform() == LinuxX11 ? GetX11WorkArea(anchor) : Rect.Empty;
        if (workArea.IsEmpty || scale <= 0)
        {
            Width = Math.Clamp(saved.Width, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width));
            Height = Math.Clamp(saved.Height, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        }
        else
        {
            PlaceWithin(workArea, anchor, preferred, minimum, scale, offsetX: 0, offsetY: 0);
            if (Handle == 0) SourceInitialized += CompletePlacement;
            else
            {
                double windowScale = DpiScale;
                if (windowScale != scale)
                    PlaceWithin(workArea, anchor, preferred, minimum, windowScale, offsetX: 0, offsetY: 0);
                // The first workspace already has a Win32 window when its saved layout loads.
                // Setting Width and Height updates Jalium layout without resizing that native window.
                if (OperatingSystem.IsWindows())
                    _ = SetWindowPos(Handle, 0,
                        (int)Math.Round(Left * windowScale), (int)Math.Round(Top * windowScale),
                        (int)Math.Round(Width * windowScale), (int)Math.Round(Height * windowScale),
                        NoZOrder | NoActivate);
            }
        }
        if (saved.Maximized) WindowState = WindowState.Maximized;

        void CompletePlacement(object? sender, EventArgs args)
        {
            SourceInitialized -= CompletePlacement;
            if (DpiScale != scale) PlaceWithin(workArea, anchor, preferred, minimum, DpiScale, offsetX: 0, offsetY: 0);
        }
    }

    internal WorkbookWindowBounds? CaptureWorkbookWindowBounds()
    {
        if (WindowState != WindowState.Normal || ActualWidth <= 0 || ActualHeight <= 0) return null;
        return new(ToTwips(Left), ToTwips(Top), (uint)Math.Max(1, ToTwips(ActualWidth)), (uint)Math.Max(1, ToTwips(ActualHeight)));

        static int ToTwips(double value) => double.IsFinite(value)
            ? (int)Math.Clamp(Math.Round(value * TwipsPerDip), int.MinValue, int.MaxValue) : 0;
    }

    internal void PlaceWorkbookWindow(WorksWindow source, WorkbookWindowBounds? bounds, int offset)
    {
        if (bounds is not { } saved)
        {
            double cascade = Math.Min(4, offset) * 36;
            PlaceDetachedWindow(source, new Point(185 + cascade, 78 + cascade));
            return;
        }

        double left = saved.Left / TwipsPerDip, top = saved.Top / TwipsPerDip;
        var preferred = new Size(saved.Width / TwipsPerDip, saved.Height / TwipsPerDip);
        var minimum = new Size(MinWidth, MinHeight);
        double scale = OperatingSystem.IsWindows() ? Math.Max(1, GetDpiForSystem() / 96.0) : source.DpiScale;
        var position = new Point((left + 108) * scale, (top + 35) * scale);
        var workArea = OperatingSystem.IsWindows() ? GetWindowsWorkArea(position, scale) :
            OperatingSystem.IsLinux() && GetPlatform() == LinuxX11 ? GetX11WorkArea(position) : Rect.Empty;
        if (!workArea.IsEmpty)
        {
            PlaceWithin(workArea, position, preferred, minimum, scale);
        }
        else
        {
            Width = Math.Clamp(preferred.Width, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width));
            Height = Math.Clamp(preferred.Height, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        }
    }

    private void PlaceWithin(Rect area, Point anchor, Size preferred, Size minimum, double scale,
        double offsetX = 108, double offsetY = 35, bool completeWindowsPlacement = false)
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        int frameWidth = 0, frameHeight = 0;
        if (completeWindowsPlacement && GetWindowRect(Handle, out var outer) != 0 && GetClientRect(Handle, out var client) != 0)
        {
            frameWidth = Math.Max(0, (outer.Right - outer.Left) - (client.Right - client.Left));
            frameHeight = Math.Max(0, (outer.Bottom - outer.Top) - (client.Bottom - client.Top));
        }
        double availableWidth = Math.Max(1, area.Width - frameWidth) / scale;
        double availableHeight = Math.Max(1, area.Height - frameHeight) / scale;
        MinWidth = Math.Min(minimum.Width, availableWidth);
        MinHeight = Math.Min(minimum.Height, availableHeight);
        double width = Math.Clamp(preferred.Width, MinWidth, availableWidth);
        double height = Math.Clamp(preferred.Height, MinHeight, availableHeight);
        double left = area.Left / scale;
        double top = area.Top / scale;
        double x = Math.Clamp(anchor.X / scale - offsetX, left, left + (availableWidth - width));
        double y = Math.Clamp(anchor.Y / scale - offsetY, top, top + (availableHeight - height));
        if (completeWindowsPlacement)
        {
            // Win32 Width/Height assignments do not resize an initialized Jalium window.
            _ = SetWindowPos(Handle, 0, (int)Math.Round(x * scale), (int)Math.Round(y * scale),
                (int)Math.Round(width * scale) + frameWidth, (int)Math.Round(height * scale) + frameHeight,
                NoZOrder | NoActivate);
            return;
        }
        Width = width;
        Height = height;
        Left = x;
        Top = y;
    }

    private Rect? TryGetWindowsRestoreBounds()
    {
        var placement = new WinWindowPlacement { Size = Marshal.SizeOf<WinWindowPlacement>() };
        if (GetWindowPlacement(Handle, ref placement) == 0) return null;
        var monitor = MonitorFromWindow(Handle, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || GetMonitorInfo(monitor, ref info) == 0) return null;

        var normal = placement.NormalPosition;
        if (normal.Right <= normal.Left || normal.Bottom <= normal.Top) return null;
        // Win32 reports the restored rectangle relative to the work area of a regular top-level window.
        return new Rect((normal.Left + info.WorkArea.Left - info.Screen.Left) / DpiScale,
            (normal.Top + info.WorkArea.Top - info.Screen.Top) / DpiScale,
            (normal.Right - normal.Left) / DpiScale, (normal.Bottom - normal.Top) / DpiScale);
    }

    private static Rect GetWindowsWorkArea(Point anchor, double scale)
    {
        var monitor = MonitorFromPoint(new ScreenPoint { X = (int)anchor.X, Y = (int)anchor.Y }, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != 0 && GetMonitorInfo(monitor, ref info) != 0)
        {
            var area = info.WorkArea;
            return new Rect(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top);
        }
        var fallback = SystemParameters.WorkArea;
        return new Rect(fallback.X * scale, fallback.Y * scale, fallback.Width * scale, fallback.Height * scale);
    }

    private static Rect GetX11WorkArea(Point anchor)
    {
        // Monitor bounds use screen pixels, matching the native window creation coordinates.
        var fallback = Rect.Empty;
        double nearest = double.PositiveInfinity;
        int count = GetPlatformMonitorCount();
        for (int index = 0; index < count; index++)
        {
            if (GetPlatformMonitorInfo(index, out var monitor) != 0 ||
                monitor.Width <= 0 || monitor.Height <= 0 || monitor.WorkWidth <= 0 || monitor.WorkHeight <= 0)
                continue;

            var workArea = new Rect(monitor.WorkX, monitor.WorkY, monitor.WorkWidth, monitor.WorkHeight);
            var bounds = new Rect(monitor.X, monitor.Y, monitor.Width, monitor.Height);
            if (bounds.Contains(anchor)) return workArea;
            double dx = anchor.X - Math.Clamp(anchor.X, bounds.Left, bounds.Right);
            double dy = anchor.Y - Math.Clamp(anchor.Y, bounds.Top, bounds.Bottom);
            double distance = dx * dx + dy * dy;
            if (distance < nearest || distance == nearest && monitor.IsPrimary != 0)
            {
                nearest = distance;
                fallback = workArea;
            }
        }
        return fallback;
    }

    private const uint MonitorDefaultToNearest = 2;
    private const uint NoZOrder = 0x0004;
    private const uint NoActivate = 0x0010;
    private const int LinuxX11 = 2;
    private const int LinuxWayland = 5;

    internal bool UsesWayland => OperatingSystem.IsLinux() && GetPlatform() == LinuxWayland;
    private const int X11UserPosition = 1;
    private const string PlatformLibrary = "jalium.native.platform";
    private const string X11Library = "libX11.so.6";

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForSystem();

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(ScreenPoint point, uint flags);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint window, uint flags);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowPlacement(nint window, ref WinWindowPlacement placement);

    [LibraryImport("user32.dll")]
    private static partial int SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowRect(nint window, out ScreenRect bounds);

    [LibraryImport("user32.dll")]
    private static partial int GetClientRect(nint window, out ScreenRect bounds);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static partial int GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [LibraryImport(PlatformLibrary, EntryPoint = "jalium_platform_get_current")]
    private static partial int GetPlatform();

    [LibraryImport(PlatformLibrary, EntryPoint = "jalium_platform_get_system_dpi_scale")]
    private static partial float GetPlatformDpiScale();

    [LibraryImport(PlatformLibrary, EntryPoint = "jalium_platform_get_monitor_count")]
    private static partial int GetPlatformMonitorCount();

    [LibraryImport(PlatformLibrary, EntryPoint = "jalium_platform_get_monitor_info")]
    private static partial int GetPlatformMonitorInfo(int index, out PlatformMonitor info);

    [LibraryImport(X11Library)]
    private static partial nint XOpenDisplay(nint displayName);

    [LibraryImport(X11Library)]
    private static partial int XCloseDisplay(nint display);

    [LibraryImport(X11Library)]
    private static partial int XGetWMNormalHints(nint display, nuint window, out XSizeHints hints, out nint supplied);

    [LibraryImport(X11Library)]
    private static partial void XSetWMNormalHints(nint display, nuint window, in XSizeHints hints);

    [StructLayout(LayoutKind.Sequential)]
    private struct XSizeHints
    {
        internal nint Flags;
        internal int X, Y, Width, Height;
        internal int MinWidth, MinHeight, MaxWidth, MaxHeight;
        internal int WidthIncrement, HeightIncrement;
        internal int MinAspectX, MinAspectY, MaxAspectX, MaxAspectY;
        internal int BaseWidth, BaseHeight, Gravity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { internal int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinWindowPlacement
    {
        internal int Size;
        internal uint Flags, ShowCommand;
        internal ScreenPoint MinPosition, MaxPosition;
        internal ScreenRect NormalPosition;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal int Size;
        internal ScreenRect Screen, WorkArea;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PlatformMonitor
    {
        internal int X, Y, Width, Height;
        internal int WorkX, WorkY, WorkWidth, WorkHeight;
        internal float Scale;
        internal int RefreshRate, IsPrimary;
    }
}
