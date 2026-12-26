using System.Collections.Immutable;
using System.Numerics;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using static Jalium.Works.Output.DocumentOutput;

namespace Jalium.Works.PowerPoint;

public sealed partial class PowerPointVideoPlan
{
    internal sealed class FramePainter : IDisposable
    {
        private readonly PowerPointVideoPlan _plan;
        private readonly CancellationToken _token;
        private readonly VideoRenderer _renderer;
        private readonly Func<SlideObject, TimeSpan, DecodedRaster?>? _image;
        private readonly FixedRasterSurface _surface;
        private FixedRasterSurface? _from, _to;
        private SlideMorphPlan? _morph;
        private int _transition = -1;

        internal FramePainter(PowerPointVideoPlan plan, CancellationToken token,
            Func<SlideObject, TimeSpan, DecodedRaster?>? image = null, bool preview = false)
        {
            _plan = plan;
            _token = token;
            _image = image;
            _renderer = new(plan._snapshot, preview ? 640 : plan.Options.Width, preview ? 360 : plan.Options.Height, token);
            _surface = _renderer.Surface();
        }

        internal byte[] Jpeg(PowerPointVideoFrame frame) =>
            _renderer.Encode(Paint(frame), (int)Math.Min(_plan.Options.MaximumBytes, 48 * 1024 * 1024));

        // The returned buffer belongs to this painter. Each sample may replace every pixel.
        internal FixedRasterSurface Paint(PowerPointVideoFrame frame)
        {
            _token.ThrowIfCancellationRequested();
            int index = frame.Segment;
            var segment = _plan.Segments[index];
            var slide = _plan._deck.Slides[segment.SlideNumber - 1];
            if (frame.TransitionProgress >= 1)
            {
                _morph = null;
                _transition = -1;
                var local = frame.Time - TimeSpan.FromMilliseconds(segment.ContentMilliseconds);
                _renderer.Paint(_surface, Layers(slide, frame.Animation, local), slide.Background);
            }
            else
            {
                var prior = _plan.Segments[index - 1];
                var outgoing = _plan._deck.Slides[prior.SlideNumber - 1];
                var end = _plan._cues[index - 1].Duration;
                var last = TimeSpan.FromMilliseconds(end) - TimeSpan.FromTicks(1);
                if (segment.Transition.Kind == SlideTransitionKind.Morph)
                {
                    if (_transition != index || _morph is null)
                        _morph = new(outgoing, slide);
                    var previous = _plan._cues[index - 1].At(end);
                    var morph = _morph.Frame(frame.TransitionProgress, previous.Opacities, frame.Animation.Opacities,
                        previous.Transforms, previous.Parts, frame.Animation.Parts);
                    _renderer.Paint(_surface, MorphLayers(outgoing, slide, morph, last), morph.Background,
                        morph.PreviousBackground, morph.BackgroundProgress);
                }
                else
                {
                    if (_transition != index)
                    {
                        _from ??= _renderer.Surface();
                        _to ??= _renderer.Surface();
                        _renderer.Paint(_from, Layers(outgoing, _plan._cues[index - 1].At(end), last), outgoing.Background);
                        _renderer.Paint(_to, Layers(slide, frame.Animation, TimeSpan.Zero), slide.Background);
                    }
                    Transition(_from!.BorrowImage(), _to!.BorrowImage(), _surface.BorrowImage(), segment.Transition,
                        frame.TransitionProgress, _token);
                }
                _transition = index;
            }
            return _surface;
        }

        private IEnumerable<VideoLayer> Layers(Slide slide, SlideAnimationFrame frame, TimeSpan local)
        {
            foreach (var item in slide.InheritedArtwork)
                foreach (var layer in Expand(item, Matrix3x2.Identity, 1, local)) yield return layer;
            foreach (var item in slide.Objects)
                foreach (var layer in Expand(item, Matrix3x2.Identity, 1, local, frame.Opacities, frame.Transforms, frame.Parts))
                    yield return layer;
        }

        private IEnumerable<VideoLayer> MorphLayers(Slide outgoing, Slide incoming, SlideMorphFrame frame, TimeSpan end)
        {
            bool shared = outgoing.InheritedArtwork.SequenceEqual(incoming.InheritedArtwork);
            if (!shared)
                foreach (var item in outgoing.InheritedArtwork)
                    foreach (var layer in Expand(item, Matrix3x2.Identity, 1 - frame.BackgroundProgress, end)) yield return layer;
            foreach (var item in incoming.InheritedArtwork)
                foreach (var layer in Expand(item, Matrix3x2.Identity, shared ? 1 : frame.BackgroundProgress, TimeSpan.Zero))
                    yield return layer;
            foreach (var pose in frame.Layers)
            {
                bool leaving = pose.Object.Media is not null && outgoing.Objects.Any(item => item.Id == pose.Object.Id);
                foreach (var layer in Expand(pose.Object, Matrix3x2.Identity, pose.Opacity, leaving ? end : TimeSpan.Zero,
                    transforms: pose.AnimationTransforms, parts: pose.AnimationParts, corner: pose.CornerFraction))
                    yield return layer;
            }
        }

        private IEnumerable<VideoLayer> Expand(SlideObject item, Matrix3x2 parent, double opacity, TimeSpan local,
            ImmutableDictionary<Guid, double>? opacities = null,
            ImmutableDictionary<Guid, SlideAnimationTransform>? transforms = null,
            ImmutableDictionary<Guid, ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>>? parts = null,
            double? corner = null)
        {
            _token.ThrowIfCancellationRequested();
            opacity *= opacities?.GetValueOrDefault(item.Id, 1) ?? 1;
            if (item.Hidden || opacity <= 0) yield break;
            item = FitSlideTextFrame(item);
            if (transforms is not null && transforms.TryGetValue(item.Id, out var pose))
                parent = SlideAnimationGeometry.Matrix(item, pose) * parent;
            if (item.Group is { } group)
            {
                foreach (var child in group.Children)
                    foreach (var layer in Expand(SlideObjectTree.Place(item, child), parent, opacity, local, opacities, transforms, parts))
                        yield return layer;
                yield break;
            }
            var builds = parts?.GetValueOrDefault(item.Id)?.ToDictionary(part => part.Key,
                part => new VideoPart(SlideAnimationGeometry.Matrix(item, part.Value.Transform), part.Value.Opacity));
            var picture = item.Media?.Kind == SlideMediaKind.Video ? _image?.Invoke(item, local) : null;
            yield return new(item, parent, opacity, builds, picture, corner);
        }

        private static void Transition(DecodedRaster a, DecodedRaster b, DecodedRaster target, SlideTransition settings,
            double progress, CancellationToken token)
        {
            int stride = a.Width * 4;
            if (settings.Kind is SlideTransitionKind.Push or SlideTransitionKind.Wipe)
            {
                bool push = settings.Kind == SlideTransitionKind.Push;
                bool reverse = settings.Direction is SlideTransitionDirection.Right or SlideTransitionDirection.Down;
                bool vertical = settings.Direction is SlideTransitionDirection.Up or SlideTransitionDirection.Down;
                int length = vertical ? a.Height : a.Width;
                int incoming = (int)Math.Round(length * progress);
                int offset = (reverse ? -1 : 1) * incoming;
                int start = (reverse ? 0 : length - incoming);
                for (int row = 0; row < a.Height; row++)
                {
                    token.ThrowIfCancellationRequested();
                    var destination = target.Pixels.AsSpan(row * stride, stride);
                    if (vertical)
                    {
                        bool entering = row >= start && row < start + incoming;
                        int y = push ? (row + offset + length) % length : row;
                        (entering ? b : a).Pixels.AsSpan(y * stride, stride).CopyTo(destination);
                    }
                    else
                    {
                        int from = reverse ? incoming : 0;
                        int to = reverse ? length - incoming : 0;
                        a.Pixels.AsSpan(row * stride + (push ? from + offset : from) * 4, (length - incoming) * 4)
                            .CopyTo(destination[(from * 4)..]);
                        b.Pixels.AsSpan(row * stride + (push ? to : start) * 4, incoming * 4)
                            .CopyTo(destination[(start * 4)..]);
                    }
                }
                return;
            }
            bool black = settings.Kind == SlideTransitionKind.FadeThroughBlack;
            int left = (int)Math.Round(255 * (black ? Math.Max(0, 1 - 2 * progress) : 1 - progress));
            int right = black ? (int)Math.Round(255 * Math.Max(0, 2 * progress - 1)) : 255 - left;
            for (int i = 0; i < target.Pixels.Length; i += 4)
            {
                if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                for (int channel = i; channel < i + 3; channel++)
                    target.Pixels[channel] = (byte)((a.Pixels[channel] * left + b.Pixels[channel] * right + 127) / 255);
                target.Pixels[i + 3] = 255;
            }
        }

        public void Dispose() => _renderer.Dispose();
    }
}
