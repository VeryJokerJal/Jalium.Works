using System.Runtime.InteropServices;

namespace Jalium.Works.Pdf;

internal sealed partial class WindowsPrintDevice
{
    private const uint PageNumbers = 0x00000002, NoSelection = 0x00000004, NoPageNumbers = 0x00000008,
        ReturnDc = 0x00000100, ReturnDefault = 0x00000400;
    private const uint DriverCopiesAndCollation = 0x00040000, HidePrintToFile = 0x00100000, CurrentPage = 0x00400000;
    private const uint ResultPrint = 1;
    private const int MaximumRanges = 32;

    internal static unsafe WindowsPrintDevice? ShowDialog(nint owner, PdfPrintSize paper, int pages, int current)
    {
        if (owner == 0) throw new InvalidOperationException("请在窗口中打开 PDF 打印预览。");

        Span<PrinterPageRange> ranges = stackalloc PrinterPageRange[MaximumRanges];
        ranges.Clear();
        fixed (PrinterPageRange* buffer = ranges)
        {
            var dialog = NewDialog(owner);
            dialog.Flags = ReturnDc | NoSelection | DriverCopiesAndCollation | HidePrintToFile;
            dialog.MinPage = 1;
            dialog.MaxPage = (uint)pages;
            dialog.Copies = 1;
            dialog.RangeCapacity = MaximumRanges;
            dialog.Ranges = (nint)buffer;
            try
            {
                SuggestPaper(ref dialog, paper);
                int result = PrintDlgEx(ref dialog);
                if (result < 0) throw new IOException($"无法打开系统打印对话框（0x{result:X8}）。");
                if (dialog.ResultAction != ResultPrint) return null;
                bool hasRanges = (dialog.Flags & PageNumbers) != 0;
                if (dialog.DeviceContext == 0 || dialog.RangeCount > MaximumRanges || hasRanges && dialog.RangeCount == 0)
                    throw new IOException("打印驱动返回了无效的设备或页范围。");
                ReadOnlySpan<PrinterPageRange> selected = hasRanges ? ranges[..(int)dialog.RangeCount] : default;
                var job = new WindowsPrintDevice(dialog.DeviceContext,
                    PdfPrintPages.Select(pages, current, (dialog.Flags & CurrentPage) != 0, selected));
                // PrintDlgEx has already applied the selected DEVMODE to this context.
                dialog.DeviceContext = 0;
                return job;
            }
            finally { FreeDialog(ref dialog); }
        }
    }

    private static PrintDialogData NewDialog(nint owner) => new()
    {
        Size = (uint)Marshal.SizeOf<PrintDialogData>(),
        Owner = owner,
        StartPage = uint.MaxValue
    };

    private static void SuggestPaper(ref PrintDialogData dialog, PdfPrintSize paper)
    {
        var defaults = NewDialog(dialog.Owner);
        // The property sheet requires a range buffer unless page-range controls are disabled.
        defaults.Flags = ReturnDefault | NoPageNumbers;
        try
        {
            if (PrintDlgEx(ref defaults) < 0 || defaults.DevMode == 0 || defaults.DevNames == 0 ||
                !TrySetPaper(defaults.DevMode, defaults.DevNames, paper))
                return;
            dialog.DevMode = defaults.DevMode;
            dialog.DevNames = defaults.DevNames;
            defaults.DevMode = defaults.DevNames = 0;
        }
        finally { FreeDialog(ref defaults); }
    }

    private static void FreeDialog(ref PrintDialogData dialog)
    {
        if (dialog.DevMode != 0) _ = GlobalFree(dialog.DevMode);
        if (dialog.DevNames != 0) _ = GlobalFree(dialog.DevNames);
        if (dialog.DeviceContext != 0) _ = DeleteDc(dialog.DeviceContext);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrintDialogData
    {
        internal uint Size;
        internal nint Owner, DevMode, DevNames, DeviceContext;
        internal uint Flags, Flags2, ExclusionFlags, RangeCount, RangeCapacity;
        internal nint Ranges;
        internal uint MinPage, MaxPage, Copies;
        internal nint Instance, TemplateName, Callback;
        internal uint PropertyPageCount;
        internal nint PropertyPages;
        internal uint StartPage, ResultAction;
    }

    [LibraryImport("comdlg32.dll", EntryPoint = "PrintDlgExW")]
    private static partial int PrintDlgEx(ref PrintDialogData dialog);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint memory);
}
