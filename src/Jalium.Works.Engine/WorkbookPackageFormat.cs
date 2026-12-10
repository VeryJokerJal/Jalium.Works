namespace Jalium.Works.Engine;

internal static class WorkbookPackageFormat
{
    private const string OpenXml = "application/vnd.openxmlformats-officedocument.spreadsheetml.";
    private const string Macro = "application/vnd.ms-excel.";
    private static readonly (DocumentFormat Format, string ContentType)[] MainParts =
    [
        (DocumentFormat.Xlsx, OpenXml + "sheet.main+xml"),
        (DocumentFormat.Xltx, OpenXml + "template.main+xml"),
        (DocumentFormat.Xlsm, Macro + "sheet.macroEnabled.main+xml"),
        (DocumentFormat.Xltm, Macro + "template.macroEnabled.main+xml")
    ];

    internal static string OpenFilePatterns { get; } =
        string.Join(';', MainParts.Select(part => "*" + DocumentStore.Extension(part.Format))) + ";*.xlsb;*.xls;*.xlt";

    internal static string OpenWorkbookPatterns => OpenFilePatterns + ";*.ods";

    internal static bool IsWorkbookPackage(this DocumentFormat format) =>
        format is DocumentFormat.Xlsx or DocumentFormat.Xltx or DocumentFormat.Xlsm or DocumentFormat.Xltm;

    internal static bool IsBinaryWorkbook(this DocumentFormat format) => format is DocumentFormat.Xls or DocumentFormat.Xlt;

    internal static bool IsWorkbookTemplate(this DocumentFormat format) => format is DocumentFormat.Xltx or DocumentFormat.Xltm or DocumentFormat.Xlt;

    internal static bool AllowsWorkbookVba(this DocumentFormat format) => format is DocumentFormat.Xlsm or DocumentFormat.Xltm;

    internal static DocumentFormat? Identify(string? contentType)
    {
        foreach (var part in MainParts)
            if (string.Equals(part.ContentType, contentType, StringComparison.OrdinalIgnoreCase)) return part.Format;
        return null;
    }

    internal static string MainContentType(DocumentFormat format)
    {
        foreach (var part in MainParts)
            if (part.Format == format) return part.ContentType;
        throw new ArgumentOutOfRangeException(nameof(format));
    }
}
