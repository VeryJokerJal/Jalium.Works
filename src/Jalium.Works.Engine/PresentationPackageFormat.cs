namespace Jalium.Works.Engine;

internal static class PresentationPackageFormat
{
    private const string Office = "application/vnd.openxmlformats-officedocument.presentationml.";
    private const string Macro = "application/vnd.ms-powerpoint.";
    private static readonly (DocumentFormat Format, string ContentType)[] MainParts =
    [
        (DocumentFormat.Pptx, Office + "presentation.main+xml"),
        (DocumentFormat.Potx, Office + "template.main+xml"),
        (DocumentFormat.Ppsx, Office + "slideshow.main+xml"),
        (DocumentFormat.Pptm, Macro + "presentation.macroEnabled.main+xml"),
        (DocumentFormat.Potm, Macro + "template.macroEnabled.main+xml"),
        (DocumentFormat.Ppsm, Macro + "slideshow.macroEnabled.main+xml")
    ];

    internal static bool IsPresentationPackage(this DocumentFormat format) => format is
        DocumentFormat.Pptx or DocumentFormat.Potx or DocumentFormat.Ppsx or DocumentFormat.Pptm or DocumentFormat.Potm or DocumentFormat.Ppsm;

    internal static bool AllowsVba(this DocumentFormat format) => format is DocumentFormat.Pptm or DocumentFormat.Potm or DocumentFormat.Ppsm;
    internal static bool IsPresentationTemplate(this DocumentFormat format) => format is DocumentFormat.Potx or DocumentFormat.Potm;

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
