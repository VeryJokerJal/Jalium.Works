using System.Runtime.CompilerServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>Reusable outline paths and device masks for the immutable scenes of one Word preview.</summary>
internal sealed class PreviewGlyphCache(RenderCacheBudget budget)
{
    // The key must not pin a multi-megabyte font after its last scene has been evicted.
    // A face instance identifies a particular font file and face within a collection.
    private readonly ConditionalWeakTable<ManagedOpenTypeFace, object> _faces = new();
    private readonly record struct Key(object Face, ushort Glyph, float Em, uint Color);
    private readonly record struct Glyph(FixedPathSegment[]? Outline, HintedGlyphMask Mask);
    private readonly RenderCache<Key, Glyph> _entries = new(budget);
    private long _generation;

    internal RenderCacheStatistics Statistics
    {
        get { lock (_entries) return _entries.Statistics; }
    }

    internal void Configure(RenderCacheBudget limits)
    {
        lock (_entries)
        {
            _generation++;
            _entries.Configure(limits);
        }
    }

    internal void Clear()
    {
        lock (_entries)
        {
            _generation++;
            _entries.Clear();
            _faces.Clear();
        }
    }

    internal Frame BeginFrame()
    {
        lock (_entries) return new(this, _generation);
    }

    // A clear or a budget change is a barrier even when a background renderer is mid-glyph.
    internal sealed class Frame(PreviewGlyphCache owner, long generation)
    {
        private Key For(ManagedOpenTypeFace face, ushort glyph, float em, uint color) =>
            new(owner._faces.GetValue(face, static _ => new object()), glyph, em, color);

        internal FixedPathSegment[]? Outline(ManagedOpenTypeFace face, ushort id)
        {
            lock (owner._entries)
                return generation == owner._generation && owner._entries.TryGet(For(face, id, 0, 0), out var glyph)
                    ? glyph.Outline : null;
        }

        internal void Store(ManagedOpenTypeFace face, ushort id, FixedPathSegment[] path)
        {
            lock (owner._entries)
                if (generation == owner._generation)
                    owner._entries.Store(For(face, id, 0, 0), new(path, default), 96L + 32L * path.Length);
        }

        internal HintedGlyphMask? Mask(ManagedOpenTypeFace face, ushort id, float em, uint color)
        {
            lock (owner._entries)
                return generation == owner._generation && owner._entries.TryGet(For(face, id, em, color), out var glyph)
                    ? glyph.Mask : null;
        }

        internal void Store(ManagedOpenTypeFace face, ushort id, float em, uint color, HintedGlyphMask mask)
        {
            lock (owner._entries)
                if (generation == owner._generation)
                    owner._entries.Store(For(face, id, em, color), new(null, mask), 96L + (mask.Image?.Pixels.Length ?? 0));
        }
    }
}
