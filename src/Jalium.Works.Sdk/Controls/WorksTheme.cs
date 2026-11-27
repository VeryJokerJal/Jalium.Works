using Jalium.UI;

namespace Jalium.Works.Sdk.UI;

internal static class WorksTheme
{
    internal static ResourceDictionary Load(Type editorType, string componentPath)
    {
        var load = ResourceDictionary.SourceLoader
            ?? throw new InvalidOperationException("Initialize the Jalium application before loading a Works theme.");
        var uri = new Uri(componentPath, UriKind.Relative);
        var source = new ResourceDictionary { Source = uri };
        var theme = load(source, uri, editorType.Assembly);
        return theme is not null && theme.TryGetValue(editorType, out var style) && style is Style
            ? theme
            : throw new InvalidOperationException($"The default theme for {editorType.Name} could not be loaded.");
    }
}
