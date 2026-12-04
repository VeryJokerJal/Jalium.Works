using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Jalium.Works.Pdf;

/// <summary>Owns the printer DC returned by the system print dialog for one fixed-page job.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsPrintDevice : IDisposable
{
    private const int HorizontalResolution = 8, VerticalResolution = 10, DotsPerInchX = 88, DotsPerInchY = 90,
        PhysicalWidth = 110, PhysicalHeight = 111, PhysicalOffsetX = 112, PhysicalOffsetY = 113;
    private readonly PrinterContext _context;
    private bool _started;

    private WindowsPrintDevice(nint dc, IEnumerable<int> pages)
    {
        _context = new(dc);
        Pages = pages;
    }

    internal IEnumerable<int> Pages { get; }
    private nint Handle => _context.DangerousGetHandle();

    internal PrinterPageMetrics Metrics => new(GetDeviceCaps(Handle, HorizontalResolution), GetDeviceCaps(Handle, VerticalResolution),
        GetDeviceCaps(Handle, PhysicalWidth), GetDeviceCaps(Handle, PhysicalHeight), GetDeviceCaps(Handle, PhysicalOffsetX),
        GetDeviceCaps(Handle, PhysicalOffsetY), GetDeviceCaps(Handle, DotsPerInchX), GetDeviceCaps(Handle, DotsPerInchY));

    internal unsafe bool BeginDocument(string title)
    {
        fixed (char* name = title)
        {
            var info = new DocInfo { Size = sizeof(DocInfo), Name = (nint)name };
            if (StartDoc(Handle, in info) <= 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error is 63 or 1223) return false; // ERROR_PRINT_CANCELLED or ERROR_CANCELLED.
                throw DeviceError("无法启动打印任务", error);
            }
        }
        _started = true;
        return true;
    }

    internal unsafe void PrintPage(PrinterPagePlacement placement, int width, int height, ReadOnlySpan<byte> bgra)
    {
        if (!_started) throw new InvalidOperationException("请先启动打印任务。");
        if (width <= 0 || height <= 0 || bgra.Length != 4L * width * height)
            throw new InvalidDataException("打印页面位图的尺寸与像素数据不一致。");
        if (StartPage(Handle) <= 0) throw DeviceError("无法开始打印页面", Marshal.GetLastPInvokeError());

        const int halftone = 4;
        _ = SetStretchBltMode(Handle, halftone);
        _ = SetBrushOrgEx(Handle, 0, 0, 0);
        var bitmap = new BitmapInfo
        {
            Size = (uint)sizeof(BitmapInfo),
            Width = width,
            Height = -height, // The page pixels are ordered from top to bottom.
            Planes = 1,
            Bits = 32,
            ImageSize = (uint)bgra.Length
        };
        fixed (byte* pixels = bgra)
        {
            const uint rgbColors = 0, sourceCopy = 0x00cc0020;
            int lines = StretchDibits(Handle, placement.X, placement.Y, placement.Width, placement.Height,
                0, 0, width, height, pixels, in bitmap, rgbColors, sourceCopy);
            if (lines is 0 or -1) throw DeviceError("驱动无法绘制打印页面", Marshal.GetLastPInvokeError());
        }
        if (EndPage(Handle) <= 0) throw DeviceError("无法提交打印页面", Marshal.GetLastPInvokeError());
    }

    internal void EndDocument()
    {
        if (EndDoc(Handle) <= 0) throw DeviceError("无法提交打印任务", Marshal.GetLastPInvokeError());
        _started = false;
    }

    public void Dispose()
    {
        if (_started)
        {
            _ = AbortDoc(Handle);
            _started = false;
        }
        _context.Dispose();
    }

    private static IOException DeviceError(string message, int error) =>
        new(error == 0 ? message + "。" : $"{message}（Windows 错误 {error}）。");

    private sealed class PrinterContext : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal PrinterContext(nint dc) : base(ownsHandle: true) => SetHandle(dc);
        protected override bool ReleaseHandle() => DeleteDc(handle) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DocInfo
    {
        internal int Size;
        internal nint Name, Output, DataType;
        internal uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, Bits;
        internal uint Compression, ImageSize;
        internal int XPixelsPerMeter, YPixelsPerMeter;
        internal uint ColorsUsed, ColorsImportant;
    }

    [LibraryImport("gdi32.dll", EntryPoint = "StartDocW", SetLastError = true)]
    private static partial int StartDoc(nint dc, in DocInfo info);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial int StartPage(nint dc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial int EndPage(nint dc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial int EndDoc(nint dc);

    [LibraryImport("gdi32.dll")]
    private static partial int AbortDoc(nint dc);

    [LibraryImport("gdi32.dll", EntryPoint = "DeleteDC")]
    private static partial int DeleteDc(nint dc);

    [LibraryImport("gdi32.dll")]
    private static partial int GetDeviceCaps(nint dc, int index);

    [LibraryImport("gdi32.dll")]
    private static partial int SetStretchBltMode(nint dc, int mode);

    [LibraryImport("gdi32.dll")]
    private static partial int SetBrushOrgEx(nint dc, int x, int y, nint previous);

    [LibraryImport("gdi32.dll", EntryPoint = "StretchDIBits", SetLastError = true)]
    private static unsafe partial int StretchDibits(nint dc, int x, int y, int width, int height, int sourceX, int sourceY,
        int sourceWidth, int sourceHeight, byte* bits, in BitmapInfo bitmap, uint colorMode, uint operation);
}
