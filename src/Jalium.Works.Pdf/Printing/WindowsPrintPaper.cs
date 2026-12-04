using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Pdf;

internal sealed partial class WindowsPrintDevice
{
    private const uint DmOrientation = 0x00000001, DmPaperSize = 0x00000002,
        DmPaperLength = 0x00000004, DmPaperWidth = 0x00000008, DmFormName = 0x00010000;
    // Offsets in the public DEVMODEW prefix. The private driver tail stays intact.
    private const int ModeSize = 68, DriverExtra = 70, Fields = 72, Orientation = 76,
        PaperCode = 78, PaperLength = 80, PaperWidth = 82;
    private const ushort DcFields = 1, DcPapers = 2, DcPaperSize = 3, DcMinExtent = 4, DcMaxExtent = 5, DcOrientation = 17;
    private const int MaximumForms = 4_096;

    private static unsafe bool TrySetPaper(nint modeMemory, nint namesMemory, PdfPrintSize paper)
    {
        if (!TryReadPrinterNames(namesMemory, out string printer, out string port)) return false;
        nuint size = GlobalSize(modeMemory);
        if (size < PaperWidth + sizeof(short) || size > 2 * ushort.MaxValue) return false;
        nint data = GlobalLock(modeMemory);
        if (data == 0) return false;
        try
        {
            Span<byte> current = new((void*)data, (int)size);
            int publicSize = ReadUInt16LittleEndian(current[ModeSize..]);
            int driverSize = ReadUInt16LittleEndian(current[DriverExtra..]);
            if (publicSize < PaperWidth + sizeof(short) || publicSize + driverSize > current.Length)
                return false;

            int capabilities = DeviceCapabilities(printer, port, DcFields, 0, data);
            if (capabilities == -1) return false;
            var supported = unchecked((uint)capabilities);
            bool landscape = paper.Width > paper.Height && (supported & DmOrientation) != 0 &&
                DeviceCapabilities(printer, port, DcOrientation, 0, data) > 0;
            const double tenthsPerDip = 254.0 / 96;
            double width = (landscape ? paper.Height : paper.Width) * tenthsPerDip;
            double length = (landscape ? paper.Width : paper.Height) * tenthsPerDip;
            if (!(width is >= 1 and <= short.MaxValue && length is >= 1 and <= short.MaxValue)) return false;
            var dimensions = new PaperDimensions((int)Math.Round(width), (int)Math.Round(length));
            ushort form = (supported & DmPaperSize) != 0 ? MatchPaper(printer, port, data, dimensions) : (ushort)0;
            bool custom = form == 0 && (supported & (DmPaperLength | DmPaperWidth)) == (DmPaperLength | DmPaperWidth) &&
                SupportsCustomPaper(printer, port, data, dimensions);
            if (form == 0 && !custom) return false;

            byte[] requested = current.ToArray();
            var flags = ReadUInt32LittleEndian(requested.AsSpan(Fields));
            flags = (flags & ~(DmPaperSize | DmPaperWidth | DmPaperLength | DmFormName)) | (supported & DmPaperSize);
            WriteUInt16LittleEndian(requested.AsSpan(PaperCode), form);
            if ((supported & DmOrientation) != 0)
            {
                flags |= DmOrientation;
                WriteInt16LittleEndian(requested.AsSpan(Orientation), (short)(landscape ? 2 : 1));
            }
            if (custom)
            {
                flags |= DmPaperWidth | DmPaperLength;
                WriteInt16LittleEndian(requested.AsSpan(PaperWidth), (short)dimensions.Width);
                WriteInt16LittleEndian(requested.AsSpan(PaperLength), (short)dimensions.Height);
            }
            WriteUInt32LittleEndian(requested.AsSpan(Fields), flags);
            return NormalizePaper(printer, current, requested);
        }
        finally { _ = GlobalUnlock(modeMemory); }
    }

    private static unsafe bool NormalizePaper(string printer, Span<byte> current, byte[] requested)
    {
        if (OpenPrinter(printer, out nint handle, 0) == 0) return false;
        try
        {
            int size = DocumentProperties(0, handle, printer, 0, 0, 0);
            if (size < PaperWidth + sizeof(short) || size > current.Length) return false;
            var normalized = new byte[size];
            fixed (byte* input = requested)
            fixed (byte* output = normalized)
            {
                const uint inAndOutBuffer = 10;
                if (DocumentProperties(0, handle, printer, (nint)output, (nint)input, inAndOutBuffer) != 1)
                    return false;
            }
            normalized.CopyTo(current);
            return true;
        }
        finally { _ = ClosePrinter(handle); }
    }

    private static unsafe ushort MatchPaper(string printer, string port, nint mode, PaperDimensions desired)
    {
        int count = DeviceCapabilities(printer, port, DcPapers, 0, mode);
        if (count is < 1 or > MaximumForms || DeviceCapabilities(printer, port, DcPaperSize, 0, mode) != count) return 0;
        // DeviceCapabilities takes no length argument. Allow room for the full profile even if the list changes.
        var forms = new ushort[MaximumForms];
        var dimensions = new PaperDimensions[MaximumForms];
        fixed (ushort* ids = forms)
        fixed (PaperDimensions* sizes = dimensions)
        {
            if (DeviceCapabilities(printer, port, DcPapers, (nint)ids, mode) != count ||
                DeviceCapabilities(printer, port, DcPaperSize, (nint)sizes, mode) != count) return 0;
        }
        int nearest = int.MaxValue;
        ushort match = 0;
        for (int index = 0; index < count; index++)
        {
            long dw = Math.Abs(dimensions[index].Width - (long)desired.Width);
            long dh = Math.Abs(dimensions[index].Height - (long)desired.Height);
            if (forms[index] == 0 || dw > 5 || dh > 5 || dw + dh >= nearest) continue;
            nearest = (int)(dw + dh);
            match = forms[index];
        }
        return match;
    }

    private static bool SupportsCustomPaper(string printer, string port, nint mode, PaperDimensions desired)
    {
        int minimum = DeviceCapabilities(printer, port, DcMinExtent, 0, mode);
        int maximum = DeviceCapabilities(printer, port, DcMaxExtent, 0, mode);
        return minimum > 0 && maximum > 0 &&
            desired.Width >= (minimum & 0xffff) && desired.Width <= (maximum & 0xffff) &&
            desired.Height >= (minimum >> 16) && desired.Height <= (maximum >> 16);
    }

    private static unsafe bool TryReadPrinterNames(nint memory, out string printer, out string port)
    {
        printer = port = "";
        nuint size = GlobalSize(memory);
        if (size < 8 || size > ushort.MaxValue) return false;
        nint data = GlobalLock(memory);
        if (data == 0) return false;
        try
        {
            ReadOnlySpan<char> names = new((void*)data, (int)size / sizeof(char));
            printer = ReadName(names, names[1]);
            port = ReadName(names, names[2]);
            return printer.Length != 0 && port.Length != 0;
        }
        finally { _ = GlobalUnlock(memory); }

        static string ReadName(ReadOnlySpan<char> names, int offset)
        {
            if (offset < 4 || offset >= names.Length) return "";
            int end = names[offset..].IndexOf('\0');
            return end < 0 ? "" : new string(names.Slice(offset, end));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PaperDimensions(int Width, int Height);

    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial int GlobalUnlock(nint memory);

    [LibraryImport("winspool.drv", EntryPoint = "DeviceCapabilitiesW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeviceCapabilities(string printer, string port, ushort capability, nint destination, nint devMode);

    [LibraryImport("winspool.drv", EntryPoint = "OpenPrinterW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int OpenPrinter(string name, out nint printer, nint defaults);

    [LibraryImport("winspool.drv", EntryPoint = "DocumentPropertiesW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DocumentProperties(nint owner, nint printer, string deviceName, nint output, nint input, uint mode);

    [LibraryImport("winspool.drv")]
    private static partial int ClosePrinter(nint printer);
}
