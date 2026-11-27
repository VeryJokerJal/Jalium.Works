using System.Runtime.InteropServices;
using Jalium.UI;

namespace Jalium.Works.PowerPoint;

internal static class PresentationDisplays
{
    private const uint NearestMonitor = 2;
    private const uint KeepZOrderAndActivation = 0x0004 | 0x0010 | 0x0200;

    internal static IReadOnlyList<Display> List()
    {
        var result = new List<Display>();
        if (!OperatingSystem.IsWindows()) return result;
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info) != 0 && info.Bounds.Width > 0 && info.Bounds.Height > 0 &&
                info.WorkArea.Width > 0 && info.WorkArea.Height > 0)
                result.Add(new Display(monitor, info.Bounds, info.WorkArea, (info.Flags & 1) != 0));
            return 1;
        }, 0);
        return result.OrderByDescending(item => item.Primary).ThenBy(item => item.Bounds.Left)
            .ThenBy(item => item.Bounds.Top).ToArray();
    }

    internal static nint Of(Window window) => OperatingSystem.IsWindows() && window.Handle != 0
        ? MonitorFromWindow(window.Handle, NearestMonitor) : 0;

    internal static bool Place(Window window, Area bounds) => OperatingSystem.IsWindows() && window.Handle != 0 &&
        SetWindowPos(window.Handle, 0, bounds.Left, bounds.Top, bounds.Width, bounds.Height, KeepZOrderAndActivation) != 0;

    internal readonly record struct Display(nint Handle, Area Bounds, Area WorkArea, bool Primary);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Area(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;

        internal static Area FromSize(int left, int top, int width, int height) => new(left, top, left + width, top + height);

        internal Area Center(int width, int height)
        {
            width = Math.Min(width, Width);
            height = Math.Min(height, Height);
            return FromSize(Left + (Width - width) / 2, Top + (Height - height) / 2, width, height);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        internal uint Size;
        internal Area Bounds;
        internal Area WorkArea;
        internal uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int MonitorCallback(nint monitor, nint context, nint bounds, nint data);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int EnumDisplayMonitors(nint context, nint bounds, MonitorCallback callback, nint data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    private static extern int GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
