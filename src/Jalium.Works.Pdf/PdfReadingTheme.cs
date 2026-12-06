using Jalium.Works.Sdk;

namespace Jalium.Works.Pdf;

/// <summary>Chooses a color palette for the PDF reading preview.</summary>
public enum PdfReadingTheme
{
    Original = (int)DocumentReadingTheme.Original,
    Dark = (int)DocumentReadingTheme.Dark,
    HighContrast = (int)DocumentReadingTheme.HighContrast
}
