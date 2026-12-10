using System.Collections.Immutable;
using System.Diagnostics;
using Jalium.UI.Threading;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class SlideStage
{
    private readonly Stopwatch _morphPreviewClock = new();
    private DispatcherTimer? _morphPreviewTimer;
    private (Slide From, Guid Target, SlideTransition Effect, SlideMorphPlan Plan)? _morphPreview;

    internal bool IsMorphPreviewRunning => _morphPreview is not null;

    internal bool PreviewMorph(Slide from, Slide to, SlideTransition effect, SlideMorphPlan plan)
    {
        StopMorphPreview();
        if (_artwork is null || _slide?.Id != to.Id || effect.DurationMilliseconds == 0 || WorksAppearance.GetReduceMotion(this)) return false;
        CancelConnectorInput();
        if (_morphPreviewTimer is null)
        {
            _morphPreviewTimer = new(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
            _morphPreviewTimer.Tick += UpdateMorphPreview;
            Unloaded += (_, _) => StopMorphPreview();
        }
        _morphPreview = (from, to.Id, effect, plan);
        RefreshGuideOverlay();
        RefreshTransformHandles();
        RefreshConnectorOverlay();
        _morphPreviewClock.Restart();
        UpdateMorphPreview(this, EventArgs.Empty);
        _morphPreviewTimer.Start();
        return true;
    }

    internal void StopMorphPreview()
    {
        if (_morphPreview is null) return;
        _morphPreview = null;
        _morphPreviewTimer?.Stop();
        _morphPreviewClock.Stop();
        _artwork?.ShowMotion(null);
        RefreshGuideOverlay();
        RefreshTransformHandles();
        RefreshConnectorOverlay();
    }

    private void UpdateMorphPreview(object? sender, EventArgs args)
    {
        if (_morphPreview is not { } preview) return;
        double elapsed = _morphPreviewClock.Elapsed.TotalMilliseconds;
        if (elapsed >= preview.Effect.DurationMilliseconds || WorksAppearance.GetReduceMotion(this))
        { StopMorphPreview(); return; }
        double progress = elapsed / preview.Effect.DurationMilliseconds;
        _artwork?.ShowMotion(new(preview.From, ImmutableDictionary<Guid, double>.Empty, preview.Target, preview.Effect,
            progress, preview.Plan.Frame(progress, null, null)));
    }
}
