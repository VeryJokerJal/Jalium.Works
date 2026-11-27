using PdfSharp.Pdf;

namespace Jalium.Works.Output;

internal static class PdfInputSecurity
{
    // PDFsharp resets its writer encryption after reading. The public security
    // handler is still resolved from the parsed trailer's original dictionary.
    internal static bool IsEncrypted(PdfDocument input) => input.SecurityHandler.Elements.ContainsKey("/Filter");
}
