namespace Jalium.Works.Engine;

internal static class WordPackageFormat
{
    private const string OpenXml = "application/vnd.openxmlformats-officedocument.wordprocessingml.";
    private const string Macro = "application/vnd.ms-word.";
    private static readonly (DocumentFormat Format, string ContentType)[] MainParts =
    [
        (DocumentFormat.Docx, OpenXml + "document.main+xml"),
        (DocumentFormat.Dotx, OpenXml + "template.main+xml"),
        (DocumentFormat.Docm, Macro + "document.macroEnabled.main+xml"),
        (DocumentFormat.Dotm, Macro + "template.macroEnabledTemplate.main+xml")
    ];

    internal static string OpenFilePatterns { get; } =
        string.Join(';', MainParts.Select(part => "*" + DocumentStore.Extension(part.Format)));

    internal static bool IsWordPackage(this DocumentFormat format) =>
        format is DocumentFormat.Docx or DocumentFormat.Dotx or DocumentFormat.Docm or DocumentFormat.Dotm;

    internal static bool IsWordTemplate(this DocumentFormat format) => format is DocumentFormat.Dotx or DocumentFormat.Dotm or DocumentFormat.Dot;

    internal static bool AllowsWordVba(this DocumentFormat format) => format is DocumentFormat.Docm or DocumentFormat.Dotm;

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
