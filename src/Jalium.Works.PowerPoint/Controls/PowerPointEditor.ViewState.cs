namespace Jalium.Works.PowerPoint;

/// <summary>The current editor slide and its zoom. The slide number is one-based.</summary>
public sealed record PowerPointViewState(double Zoom, int SlideNumber, Guid? SlideId = null);

public partial class PowerPointEditor
{
    /// <summary>Captures the editing view of the current presentation.</summary>
    public PowerPointViewState? CaptureViewState() => Session is not null && CurrentSlide is { } slide
        ? new(Zoom, _index + 1, slide.Id) : null;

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
        return true;
    }
}
