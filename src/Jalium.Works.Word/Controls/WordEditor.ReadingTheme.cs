using Jalium.UI;
using Jalium.UI.Media;
using Jalium.UI.Media.Effects;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    /// <summary>Identifies the document reading theme dependency property.</summary>
    public static readonly DependencyProperty ReadingThemeProperty = DependencyProperty.Register(nameof(ReadingTheme),
        typeof(DocumentReadingTheme), typeof(WordEditor),
        new PropertyMetadata(DocumentReadingTheme.Original, (owner, _) => ((WordEditor)owner).ReadingThemeChanged(),
            (_, value) => value is DocumentReadingTheme.Original or DocumentReadingTheme.Dark or DocumentReadingTheme.HighContrast
                ? value : DocumentReadingTheme.Original));

    /// <summary>Gets or sets the palette for the editor's continuous and fixed-page views.</summary>
    public DocumentReadingTheme ReadingTheme
    {
        get => (DocumentReadingTheme)GetValue(ReadingThemeProperty)!;
        set => SetValue(ReadingThemeProperty, value);
    }

    private static readonly DependencyPropertyKey PaperBackgroundPropertyKey = DependencyProperty.RegisterReadOnly(nameof(PaperBackground),
        typeof(Brush), typeof(WordEditor), new PropertyMetadata(Brushes.White));
    public static readonly DependencyProperty PaperBackgroundProperty = PaperBackgroundPropertyKey.DependencyProperty;

    private static readonly DependencyPropertyKey ContinuousReadingEffectPropertyKey = DependencyProperty.RegisterReadOnly(nameof(ContinuousReadingEffect),
        typeof(Effect), typeof(WordEditor), new PropertyMetadata(null));
    public static readonly DependencyProperty ContinuousReadingEffectProperty = ContinuousReadingEffectPropertyKey.DependencyProperty;

    /// <summary>The document background used by the continuous editor template.</summary>
    public Brush PaperBackground => (Brush)GetValue(PaperBackgroundProperty)!;

    /// <summary>The current display effect for the continuous document viewport.</summary>
    public Effect? ContinuousReadingEffect => (Effect?)GetValue(ContinuousReadingEffectProperty);

    private string? _paperBackgroundColor;

    private void RefreshPaperBackground(string? color)
    {
        if (string.Equals(_paperBackgroundColor, color, StringComparison.OrdinalIgnoreCase)) return;
        _paperBackgroundColor = color;
        SetValue(PaperBackgroundPropertyKey, color is null ? Brushes.White : UiState.Brush(color));
        RefreshContinuousReadingEffect();
    }

    private void RefreshContinuousReadingEffect() => SetValue(ContinuousReadingEffectPropertyKey,
        DocumentReadingEffectConverter.ForPage(ReadingTheme, (PaperBackground as SolidColorBrush)?.Color));

    private void ReadingThemeChanged()
    {
        if (_restoredView is { } view) _restoredView = view with { ReadingTheme = ReadingTheme };
        RefreshContinuousReadingEffect();
        _pageView?.RefreshReadingTheme();
    }
}
