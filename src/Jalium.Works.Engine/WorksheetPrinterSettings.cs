using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Engine;

internal static class WorksheetPrinterSettings
{
    // The two WORD lengths in DEVMODE bound the public structure and driver data.
    internal const int MaximumDevModeBytes = 2 * ushort.MaxValue;

    internal static bool IsCustomPaperCode(int value) => value == 0 || value >= 256;

    internal static WorksheetPaperDimensions? ReadCustomPaper(ReadOnlySpan<byte> devMode) =>
        ReadCustomPaper(devMode, deviceNameBytes: 64) ?? ReadCustomPaper(devMode, deviceNameBytes: 32);

    private static WorksheetPaperDimensions? ReadCustomPaper(ReadOnlySpan<byte> devMode, int deviceNameBytes)
    {
        // DEVMODEW and DEVMODEA have the same public fields after the fixed-size device name.
        const int fieldsOffset = 8, paperLengthOffset = 16, paperWidthOffset = 18;
        const uint paperLength = 0x00000004, paperWidth = 0x00000008;
        int minimumSize = deviceNameBytes + paperWidthOffset + sizeof(short);
        if (devMode.Length < minimumSize) return null;
        var header = devMode[deviceNameBytes..];
        int version = ReadUInt16LittleEndian(header);
        int size = ReadUInt16LittleEndian(header[4..]);
        if (version is < 0x0300 or > 0x04ff || size < minimumSize || size > devMode.Length) return null;
        uint fields = ReadUInt32LittleEndian(header[fieldsOffset..]);
        if ((fields & (paperLength | paperWidth)) != (paperLength | paperWidth)) return null;
        var dimensions = new WorksheetPaperDimensions(ReadInt16LittleEndian(header[paperWidthOffset..]) / 10.0,
            ReadInt16LittleEndian(header[paperLengthOffset..]) / 10.0);
        return dimensions.IsValid ? dimensions : null;
    }
}
