using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Jalium.Works.Output;

/// <summary>An embeddable TrueType face used by a positioned PDF glyph run.</summary>
internal sealed class NativePdfFont
{
    private readonly ManagedOpenTypeFace _face;

    internal NativePdfFont(ReadOnlyMemory<byte> sfnt, int collectionIndex = 0) :
        this(ManagedOpenTypeFace.TryOpen(sfnt, collectionIndex, out var face) ? face :
            throw new InvalidDataException("The PDF font could not be read as an OpenType face."))
    {
    }

    internal NativePdfFont(ManagedOpenTypeFace face, bool requireSubset = false)
    {
        if (!face.HasScalableOutlines || face.IsVariable)
            throw new NotSupportedException("PDF font embedding requires a supported static outline font.");
        var os2 = face.GetTable(0x4F532F32).Span;
        const int previewPrint = 0x0004, editable = 0x0008, noSubsetting = 0x0100;
        if (os2.Length < 10 || (face.EmbeddingFlags & ~(previewPrint | editable | noSubsetting)) != 0)
            throw new NotSupportedException("The font licensing flags do not permit outline embedding in PDF.");
        if (face.CanReadCffOutlines && (face.EmbeddingFlags & noSubsetting) != 0)
            throw new NotSupportedException("This CFF font requires full embedding.");
        if (face.PostScriptName is not { Length: > 0 and <= 127 } name ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new NotSupportedException("The PDF font requires a supported PostScript font name.");
        if (face.CanReadCffOutlines && name.Length > 120)
            throw new NotSupportedException("The CFF subset requires a shorter PostScript font name.");

        _face = face;
        RequireSubset = requireSubset;
        Name = name;
        FullProgramSize = face.StandaloneFontSize;
        UnitsPerEm = face.UnitsPerEm;
        Ascent = Scale(face.HheaAscent);
        Descent = Scale(face.HheaDescent);
        CapHeight = os2.Length >= 90 && BinaryPrimitives.ReadUInt16BigEndian(os2) >= 2
            ? Scale(BinaryPrimitives.ReadInt16BigEndian(os2[88..])) : Ascent;
        Bounds = (Scale(face.XMin), Scale(face.YMin), Scale(face.XMax), Scale(face.YMax));
        ItalicAngle = face.ItalicAngle;
        var post = face.GetTable(0x706F7374).Span;
        FixedPitch = post.Length >= 16 && BinaryPrimitives.ReadUInt32BigEndian(post[12..]) != 0;

    }

    internal string Name { get; }
    internal bool IsCff => _face.CanReadCffOutlines;
    internal bool RequireSubset { get; }
    internal int FullProgramSize { get; }
    internal int UnitsPerEm { get; }
    internal int GlyphCount => _face.GlyphCount;
    internal double Ascent { get; }
    internal double Descent { get; }
    internal double CapHeight { get; }
    internal double ItalicAngle { get; }
    internal bool FixedPitch { get; }
    internal (double Left, double Bottom, double Right, double Top) Bounds { get; }
    internal double Width(ushort glyph) => Scale(_face.GetAdvance(glyph));
    internal OpenTypeBounds? InkBounds(ushort glyph) => _face.GetGlyphBounds(glyph);

    internal bool TryBuildCffProgram(IReadOnlyList<(ushort Id, string Unicode)> characters, int availableBytes,
        [NotNullWhen(true)] out CffSubset? subset, CancellationToken token) =>
        CffSubsetWriter.TryBuild(_face, this, characters, availableBytes, out subset, token);

    internal bool TryBuildProgram(ReadOnlySpan<ushort> glyphs, bool preferSubset, int availableBytes,
        [NotNullWhen(true)] out byte[]? bytes, out bool subset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int fullSize = FullProgramSize;
        if (preferSubset && _face.TryCreateSubset(glyphs, Math.Min(fullSize - 1, availableBytes), out bytes, token))
        {
            subset = true;
            return true;
        }
        subset = false;
        bytes = !RequireSubset && fullSize <= availableBytes ? _face.CreateStandaloneFont() : null;
        return bytes is not null;
    }

    private double Scale(int value) => value * 1000d / UnitsPerEm;
}
