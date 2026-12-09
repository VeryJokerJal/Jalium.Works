using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public enum SlideMorphTreatment { Interpolate, InterpolateWithFade, Fade }

public sealed record SlideMorphPair(Guid OutgoingId, Guid IncomingId, SlideMorphTreatment Treatment, string? Key);
public sealed record SlideMorphAnalysis(ImmutableArray<SlideMorphPair> Pairs, int Leaving, int Entering, ImmutableArray<string> RepeatedKeys);
public sealed record SlideMorphLayer(SlideObject Object, double Opacity, double? CornerFraction = null)
{
    internal ImmutableDictionary<Guid, SlideAnimationTransform>? AnimationTransforms { get; init; }
    internal ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>? AnimationParts { get; init; }
}
public sealed record SlideMorphFrame(string? Background, string? PreviousBackground, double BackgroundProgress,
    ImmutableArray<SlideMorphLayer> Layers);

/// <summary>Deterministic object correspondences and reusable interpolation for two slide revisions.</summary>
public sealed class SlideMorphPlan
{
    private readonly Slide _outgoing;
    private readonly Slide _incoming;
    private readonly ImmutableArray<LayerPlan> _layers;

    internal SlideMorphPlan(Slide outgoing, Slide incoming)
    {
        _outgoing = outgoing;
        _incoming = incoming;
        var from = new bool[outgoing.Objects.Length];
        var to = new bool[incoming.Objects.Length];
        var bindings = ImmutableArray.CreateBuilder<SlideMorphPair>();
        var layers = ImmutableArray.CreateBuilder<LayerPlan>();

        Match(item => item.MorphKey is { } key ? (key, item.Kind) : ((string, SlideObjectKind)?)null);
        Match(item => item.MorphKey is { } key ? new ExplicitIdentity(key) : (ExplicitIdentity?)null);
        Match(Appearance);

        for (int i = 0; i < from.Length; i++)
            if (!from[i]) layers.Add(new(i, -1, SlideMorphTreatment.Fade));
        for (int i = 0; i < to.Length; i++)
            if (!to[i]) layers.Add(new(-1, i, SlideMorphTreatment.Fade));
        _layers = layers.ToImmutable();
        var duplicates = RepeatedKeys(outgoing).Concat(RepeatedKeys(incoming)).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToImmutableArray();
        Analysis = new(bindings.ToImmutable(), from.Count(matched => !matched), to.Count(matched => !matched), duplicates);

        void Match<TKey>(Func<SlideObject, TKey?> identity) where TKey : struct
        {
            var candidates = new Dictionary<TKey, Queue<int>>();
            for (int i = 0; i < from.Length; i++)
            {
                if (from[i] || identity(outgoing.Objects[i]) is not { } key) continue;
                if (!candidates.TryGetValue(key, out var bucket)) candidates.Add(key, bucket = new());
                bucket.Enqueue(i);
            }
            for (int i = 0; i < to.Length; i++)
            {
                var next = incoming.Objects[i];
                if (to[i] || identity(next) is not { } key || !candidates.TryGetValue(key, out var bucket) || !bucket.TryDequeue(out int previous)) continue;
                var prior = outgoing.Objects[previous];
                from[previous] = to[i] = true;
                var treatment = Treatment(prior, next);
                bindings.Add(new(prior.Id, next.Id, treatment, next.MorphKey));
                layers.Add(new(previous, i, treatment));
            }
        }
    }

    public SlideMorphAnalysis Analysis { get; }

    /// <summary>Evaluates progress from zero to one. Motion reduction returns the incoming frame.</summary>
    public SlideMorphFrame Evaluate(double progress, bool reduceMotion = false)
    {
        if (!double.IsFinite(progress) || progress is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(progress));
        return Frame(reduceMotion ? 1 : progress, null, null);
    }

    internal SlideMorphFrame Frame(double progress, IReadOnlyDictionary<Guid, double>? previousOpacity,
        IReadOnlyDictionary<Guid, double>? nextOpacity, ImmutableDictionary<Guid, SlideAnimationTransform>? previousTransforms = null,
        ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>? previousParts = null,
        ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>? nextParts = null)
    {
        if (progress <= 0) return Endpoint(_outgoing, previousOpacity, previousTransforms, previousParts);
        if (progress >= 1) return Endpoint(_incoming, nextOpacity, parts: nextParts);
        double time = progress * progress * (3 - 2 * progress);
        var drawings = ImmutableArray.CreateBuilder<SlideMorphLayer>();
        foreach (var layer in _layers.OrderBy(item => Z(item, time)).ThenBy(item => item.Incoming).ThenBy(item => item.Outgoing))
        {
            var source = layer.Outgoing >= 0 ? _outgoing.Objects[layer.Outgoing] : null;
            var to = layer.Incoming >= 0 ? _incoming.Objects[layer.Incoming] : null;
            double a = source is null ? 0 : Opacity(previousOpacity, source);
            double b = to is null ? 0 : Opacity(nextOpacity, to);
            var pose = source is not null ? previousTransforms?.GetValueOrDefault(source.Id, SlideAnimationTransform.Identity) ??
                SlideAnimationTransform.Identity : SlideAnimationTransform.Identity;
            if (source is null || to is null || source.Hidden || to.Hidden || layer.Treatment == SlideMorphTreatment.Fade ||
                pose.ScaleX != 1 || pose.ScaleY != 1 ||
                previousParts?.ContainsKey(source.Id) == true || nextParts?.ContainsKey(to.Id) == true)
            {
                if (source is not null) Add(source, a * (1 - time), animations: previousTransforms, parts: previousParts);
                if (to is not null) Add(to, b * time, parts: nextParts);
                continue;
            }
            if (pose != SlideAnimationTransform.Identity)
                source = SlideAnimationGeometry.Project(source, SlideAnimationGeometry.Matrix(source, pose));

            var bounds = new LogicalBounds(Lerp(source.Bounds.X, to.Bounds.X, time), Lerp(source.Bounds.Y, to.Bounds.Y, time),
                Lerp(source.Bounds.Width, to.Bounds.Width, time), Lerp(source.Bounds.Height, to.Bounds.Height, time));
            double rotation = source.Rotation % 360 + RotationDistance(source.Rotation, to.Rotation) * time;
            double size = Lerp(source.PointSize, to.PointSize, time);
            double? corner = source.Kind != to.Kind && IsRoundedShape(source) && IsRoundedShape(to)
                ? source.Kind == SlideObjectKind.Ellipse ? 1 - time : time : null;
            if (layer.Treatment == SlideMorphTreatment.InterpolateWithFade)
            {
                Add(source with { Bounds = bounds, Rotation = rotation, PointSize = size }, a * (1 - time), corner);
                Add(to with { Bounds = bounds, Rotation = rotation, PointSize = size }, b * time, corner);
            }
            else
            {
                Add(to with { Bounds = bounds, Rotation = rotation, PointSize = size, Color = Blend(source.Color, to.Color, time) ?? to.Color,
                    Fill = Blend(source.Fill, to.Fill, time), Stroke = Blend(source.Stroke, to.Stroke, time),
                    Crop = Crop(source.Crop, to.Crop, time),
                    PictureOpacity = source.PictureOpacity is null && to.PictureOpacity is null ? null :
                        Lerp(source.PictureOpacity ?? 1, to.PictureOpacity ?? 1, time) },
                    Lerp(a, b, time), corner);
            }
        }

        var background = Blend(_outgoing.Background ?? "#FFFFFF", _incoming.Background ?? "#FFFFFF", time);
        return background is null ? new(_incoming.Background, _outgoing.Background, time, drawings.ToImmutable())
            : new(background, null, 1, drawings.ToImmutable());

        void Add(SlideObject item, double opacity, double? corner = null, ImmutableDictionary<Guid, SlideAnimationTransform>? animations = null,
            ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>? parts = null)
        {
            if (opacity > 0) drawings.Add(new(item, opacity, corner) { AnimationTransforms = animations, AnimationParts = parts });
        }
    }

    private double Z(LayerPlan layer, double time)
    {
        if (layer.Outgoing < 0) return (double)layer.Incoming / _incoming.Objects.Length;
        if (layer.Incoming < 0) return (double)layer.Outgoing / _outgoing.Objects.Length;
        return Lerp((double)layer.Outgoing / _outgoing.Objects.Length, (double)layer.Incoming / _incoming.Objects.Length, time);
    }

    private static SlideMorphFrame Endpoint(Slide slide, IReadOnlyDictionary<Guid, double>? opacities,
        ImmutableDictionary<Guid, SlideAnimationTransform>? animations = null,
        ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>? parts = null) =>
        new(slide.Background, null, 1, slide.Objects.Select(item => new SlideMorphLayer(item, Opacity(opacities, item))
            { AnimationTransforms = animations, AnimationParts = parts })
            .Where(layer => layer.Opacity > 0).ToImmutableArray());

    private static double Opacity(IReadOnlyDictionary<Guid, double>? opacities, SlideObject item) =>
        item.Hidden ? 0 : opacities?.GetValueOrDefault(item.Id, 1) ?? 1;

    private static IEnumerable<string> RepeatedKeys(Slide slide) => slide.Objects.Select(item => item.MorphKey).OfType<string>()
        .GroupBy(key => key, StringComparer.Ordinal).Where(group => group.Skip(1).Any()).Select(group => group.Key);

    private static AppearanceIdentity? Appearance(SlideObject item)
    {
        if (item.MorphKey is not null) return null;
        if (item.Kind == SlideObjectKind.Image && (item.Visual?.AssetId ?? item.OriginalPictureAssetId ?? item.AssetId) is { } id)
            return new(item.Kind, id, null, null, null, null);
        if (item.Kind is not (SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse or SlideObjectKind.Line)) return null;
        return item.Text.Length > 0 ? new(item.Kind, null, item.Text, null, null, null)
            : new(item.Kind, null, null, item.Fill, item.Stroke, item.Color);
    }

    private static SlideMorphTreatment Treatment(SlideObject from, SlideObject to)
    {
        if (!Movable(from) || !Movable(to) || from.Kind != to.Kind && !(IsRoundedShape(from) && IsRoundedShape(to)))
            return SlideMorphTreatment.Fade;
        bool same = from.AssetId == to.AssetId && from.Visual == to.Visual && from.Text == to.Text && from.Bold == to.Bold && from.Alignment == to.Alignment &&
            from.FlipHorizontal == to.FlipHorizontal && from.FlipVertical == to.FlipVertical &&
            from.TextBox == to.TextBox && SameRichText(from.RichText, to.RichText) &&
            Blendable(from.Color, to.Color) && Blendable(from.Fill, to.Fill) && Blendable(from.Stroke, to.Stroke);
        return same ? SlideMorphTreatment.Interpolate : SlideMorphTreatment.InterpolateWithFade;
    }

    private static bool Movable(SlideObject item) => item.Kind is SlideObjectKind.Image or SlideObjectKind.Text or SlideObjectKind.Line || IsRoundedShape(item);

    private static bool IsRoundedShape(SlideObject item) => item.Kind is SlideObjectKind.Rectangle or SlideObjectKind.Ellipse;

    private static bool SameRichText(SlideRichText? from, SlideRichText? to)
    {
        if (from == to) return true;
        if (from is null || to is null || from.Paragraphs.Length != to.Paragraphs.Length) return false;
        for (int i = 0; i < from.Paragraphs.Length; i++)
        {
            var a = from.Paragraphs[i];
            var b = to.Paragraphs[i];
            if (a with { Runs = [] } != b with { Runs = [] } || !a.Runs.SequenceEqual(b.Runs)) return false;
        }
        return true;
    }

    private static double Lerp(double from, double to, double time) => (1 - time) * from + to * time;

    private static double RotationDistance(double from, double to) => ((to % 360 - from % 360 + 900) % 360) - 180;

    private static ImageCrop? Crop(ImageCrop? from, ImageCrop? to, double time)
    {
        if (from is null && to is null) return null;
        var a = from ?? new ImageCrop(0, 0, 0, 0);
        var b = to ?? new ImageCrop(0, 0, 0, 0);
        return new(Lerp(a.Left, b.Left, time), Lerp(a.Top, b.Top, time), Lerp(a.Right, b.Right, time), Lerp(a.Bottom, b.Bottom, time));
    }

    private static bool Blendable(string? from, string? to) => string.Equals(from, to, StringComparison.OrdinalIgnoreCase) ||
        TryRgb(from, out _) && TryRgb(to, out _);

    private static string? Blend(string? from, string? to, double time)
    {
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return to;
        if (!TryRgb(from, out uint a) || !TryRgb(to, out uint b)) return null;
        uint rgb = Channel(16) << 16 | Channel(8) << 8 | Channel(0);
        return $"#{rgb:X6}";

        uint Channel(int shift) => (uint)Math.Round(Lerp((a >> shift) & 255, (b >> shift) & 255, time), MidpointRounding.AwayFromZero);
    }

    private static bool TryRgb(string? value, out uint rgb)
    {
        rgb = 0;
        return value is { Length: 7 } && value[0] == '#' && uint.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out rgb);
    }

    private readonly record struct ExplicitIdentity(string Value);
    private readonly record struct AppearanceIdentity(SlideObjectKind Kind, Guid? Asset, string? Text, string? Fill, string? Stroke, string? Ink);
    private readonly record struct LayerPlan(int Outgoing, int Incoming, SlideMorphTreatment Treatment);
}
