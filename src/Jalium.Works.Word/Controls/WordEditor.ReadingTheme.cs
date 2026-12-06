using Jalium.UI;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    /// <summary>Identifies the fixed-page reading theme dependency property.</summary>
    public static readonly DependencyProperty ReadingThemeProperty = DependencyProperty.Register(nameof(ReadingTheme),
        typeof(DocumentReadingTheme), typeof(WordEditor),
        new PropertyMetadata(DocumentReadingTheme.Original, (owner, _) => ((WordEditor)owner).ReadingThemeChanged(),
            (_, value) => value is DocumentReadingTheme.Original or DocumentReadingTheme.Dark or DocumentReadingTheme.HighContrast
                ? value : DocumentReadingTheme.Original));

    /// <summary>Gets or sets the palette for the editor's fixed-page view.</summary>
    public DocumentReadingTheme ReadingTheme
    {
        get => (DocumentReadingTheme)GetValue(ReadingThemeProperty)!;
        set => SetValue(ReadingThemeProperty, value);
    }

    private void ReadingThemeChanged()
    {
        if (_restoredView is { } view) _restoredView = view with { ReadingTheme = ReadingTheme };
        _pageView?.RefreshReadingTheme();
    }
}
