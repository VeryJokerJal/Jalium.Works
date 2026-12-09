namespace Jalium.Works.Engine;

internal static class TextBibliography
{
    internal const string Namespace = "http://schemas.openxmlformats.org/officeDocument/2006/bibliography";

    internal static bool IsCitation(string code)
    {
        var source = code.AsSpan().TrimStart();
        return source.StartsWith("CITATION", StringComparison.OrdinalIgnoreCase) &&
            (source.Length == 8 || char.IsWhiteSpace(source[8]));
    }
}
