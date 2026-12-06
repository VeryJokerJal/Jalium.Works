using Jalium.UI;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>The current editor slide and its zoom. The slide number is one-based.</summary>
public sealed record PowerPointViewState(double Zoom, int SlideNumber, Guid? SlideId = null)
{
    public DocumentReadingTheme ReadingTheme { get; init; }
}

public partial class PowerPointEditor
{
    /// <summary>Identifies the document reading theme dependency property.</summary>
    public static readonly DependencyProperty ReadingThemeProperty = DependencyProperty.Register(nameof(ReadingTheme),
        typeof(DocumentReadingTheme), typeof(PowerPointEditor),
        new PropertyMetadata(DocumentReadingTheme.Original, null, (_, value) =>
            value is DocumentReadingTheme.Original or DocumentReadingTheme.Dark or DocumentReadingTheme.HighContrast
                ? value : DocumentReadingTheme.Original));

    /// <summary>Gets or sets the palette for the presentation editor canvas.</summary>
    public DocumentReadingTheme ReadingTheme
    {
        get => (DocumentReadingTheme)GetValue(ReadingThemeProperty)!;
        set => SetValue(ReadingThemeProperty, value);
    }
    /// <summary>Captures the editing view of the current presentation.</summary>
    public PowerPointViewState? CaptureViewState() => Session is not null && CurrentSlide is { } slide
        ? new(Zoom, _index + 1, slide.Id) { ReadingTheme = ReadingTheme } : null;

    /// <summary>Restores an editing view by slide identity, falling back to its position in the current presentation.</summary>
    public bool RestoreViewState(PowerPointViewState view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (Session is null || _document is not { Slides.Length: > 0 } deck) return false;
        var identified = view.SlideId is { } id ? deck.Slides.FirstOrDefault(slide => slide.Id == id) : null;
        int index = identified is null ? Math.Clamp(view.SlideNumber, 1, deck.Slides.Length) - 1 : deck.Slides.IndexOf(identified);
        Select(index);
        if (_index != index) return false;
        Zoom = view.Zoom;
        ReadingTheme = view.ReadingTheme;
        return true;
    }
}
