using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Jalium.UI;

namespace Jalium.Works.Sdk.UI;

internal static partial class WorksClipboardHost
{
    // The general Windows data object decodes registered text formats as UTF-8.
    // Read native RTF bytes directly so legacy code pages and \bin payloads survive.
    [SupportedOSPlatform("windows")]
    private static byte[]? ReadNativeRtfBytes()
    {
        uint format = RegisterClipboardFormat(DataFormats.Rtf);
        if (format == 0 || OpenClipboard(0) == 0) return null;
        try
        {
            nint handle = GetClipboardData(format);
            if (handle == 0) return null;
            nuint size = GlobalSize(handle);
            if (size is 0 or > WorksClipboard.MaximumRtfClipboardBytes) return null;
            nint memory = GlobalLock(handle);
            if (memory == 0) return null;
            try
            {
                var data = new byte[(int)size];
                Marshal.Copy(memory, data, 0, data.Length);
                return data;
            }
            finally { _ = GlobalUnlock(handle); }
        }
        finally { _ = CloseClipboard(); }
    }

    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormat(string format);
    [LibraryImport("user32.dll")]
    private static partial int OpenClipboard(nint window);
    [LibraryImport("user32.dll")]
    private static partial int CloseClipboard();
    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);
    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(nint memory);
    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32.dll")]
    private static partial int GlobalUnlock(nint memory);
}
