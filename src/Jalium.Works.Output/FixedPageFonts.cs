using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;

namespace Jalium.Works.Output;

[Flags]
public enum FixedPageFontIssue { None = 0, RequestedFamilyMissing = 1, StyleSubstituted = 2, GlyphFallback = 4, MissingGlyph = 8 }

public enum FixedPageFontSource { Installed, PlatformDefault, RegisteredAsset }
public enum FixedPageFontFingerprintKind { FontFile, FaceTables }

public sealed record FixedPageFontFingerprint(string Sha256, int? CollectionIndex, FixedPageFontFingerprintKind Kind);

/// <summary>An OpenType font supplied by the host for use in fixed-page rendering and permitted PDF subsetting.</summary>
public sealed record FixedPageFontAsset(ImmutableArray<byte> Bytes, int CollectionIndex = 0);

public sealed record FixedPageFontUse(string? RequestedFamily, bool RequestedBold, bool RequestedItalic,
    string ResolvedFamily, string? ResolvedPostScriptName, int ResolvedWeight, int ResolvedWidth, int ResolvedSlant,
    FixedPageFontSource Source, FixedPageFontFingerprint? Fingerprint, FixedPageFontIssue Issues,
    ImmutableArray<int> MissingCodePoints)
{
    public bool HasDiagnostic => Issues != FixedPageFontIssue.None;
}

internal sealed class FixedPageFontCollector
{
    private const int MaximumDecisions = 256, MaximumMissingScalars = 32, MaximumNameLength = 128;
    private readonly Dictionary<FixedPageFontUse, SortedSet<int>> _uses = [];
    internal bool IsComplete { get; private set; } = true;

    internal void Record(FixedPageFontUse use, ImmutableArray<int> missing)
    {
        if (use.RequestedFamily?.Length > MaximumNameLength || use.ResolvedFamily.Length > MaximumNameLength ||
            use.ResolvedPostScriptName?.Length > MaximumNameLength)
        {
            IsComplete = false;
            return;
        }
        if (!_uses.TryGetValue(use, out var scalars))
        {
            if (_uses.Count == MaximumDecisions)
            {
                IsComplete = false;
                return;
            }
            _uses.Add(use, scalars = []);
        }
        if (missing.IsDefaultOrEmpty) return;
        foreach (int codePoint in missing)
        {
            if (!scalars.Add(codePoint) || scalars.Count <= MaximumMissingScalars) continue;
            IsComplete = false;
            scalars.Remove(scalars.Max);
        }
    }

    internal void Merge(ImmutableArray<FixedPageFontUse> uses, bool isComplete = true)
    {
        IsComplete &= isComplete;
        if (uses.IsDefaultOrEmpty) return;
        foreach (var use in uses)
            Record(use with { MissingCodePoints = [] }, use.MissingCodePoints);
    }

    internal ImmutableArray<FixedPageFontUse> Snapshot() => _uses
        .OrderBy(entry => entry.Key.RequestedFamily, StringComparer.Ordinal)
        .ThenBy(entry => entry.Key.RequestedBold).ThenBy(entry => entry.Key.RequestedItalic)
        .ThenBy(entry => entry.Key.ResolvedFamily, StringComparer.Ordinal)
        .ThenBy(entry => entry.Key.ResolvedPostScriptName, StringComparer.Ordinal)
        .ThenBy(entry => entry.Key.ResolvedWeight).ThenBy(entry => entry.Key.ResolvedWidth).ThenBy(entry => entry.Key.ResolvedSlant)
        .ThenBy(entry => entry.Key.Source).ThenBy(entry => entry.Key.Fingerprint?.Kind)
        .ThenBy(entry => entry.Key.Fingerprint?.Sha256, StringComparer.Ordinal)
        .ThenBy(entry => entry.Key.Fingerprint?.CollectionIndex).ThenBy(entry => entry.Key.Issues)
        .Select(entry => entry.Key with { MissingCodePoints = [.. entry.Value] }).ToImmutableArray();
}

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private const string DefaultFontFamily = "Segoe UI";
        private const int HanFallbackSample = 0x4E2D;
        private const int FingerprintByteLimit = 64 * 1024 * 1024;
        private static readonly string[] FontFallbackLanguages = ["zh-CN"];
        private readonly Dictionary<FontRequest, PrimaryFont> _primaryFonts = [];
        private readonly Dictionary<FontRequest, SelectedFont?> _hanFonts = [];
        private readonly Dictionary<(FontRequest Request, string Element), GlyphFont> _glyphFonts = [];
        private readonly Dictionary<(SKTypeface Face, float Points), SKFont> _fontSizes = [];
        private readonly Dictionary<(SKTypeface Face, FixedPageFontSource Source), SelectedFont> _selectedFonts = [];
        private readonly HashSet<SKTypeface> _ownedTypefaces = [];
        private HashSet<string>? _installedFamilies;
        private Dictionary<string, List<SelectedFont>>? _registeredFonts;
        internal FixedPageFontCollector? FontUsage { get; set; }
        internal ImmutableArray<FixedPageFontAsset> FontAssets { private get; init; }

        private SKFont Font(TextPiece style, string element)
        {
            var request = new FontRequest(string.IsNullOrWhiteSpace(style.Family) ? null : style.Family, style.Bold, style.Italic);
            if (!_primaryFonts.TryGetValue(request, out var primary))
                _primaryFonts.Add(request, primary = ResolvePrimaryFont(request));

            var font = SizedFont(primary.Font, style.Points);
            if (font.ContainsGlyphs(element) || MissingScalars(font, element).IsEmpty)
            {
                FontUsage?.Record(primary.Font.Usage(request, primary.Issues), []);
                return font;
            }

            if (!_glyphFonts.TryGetValue((request, element), out var glyph))
            {
                glyph = ResolveGlyphFont(request, primary, style.Points, element);
                if (_glyphFonts.Count < 4_096)
                    _glyphFonts.Add((request, element), glyph);
            }
            FontUsage?.Record(glyph.Font.Usage(request, glyph.Issues), glyph.Missing);
            return SizedFont(glyph.Font, style.Points);
        }

        private PrimaryFont ResolvePrimaryFont(FontRequest request)
        {
            var registered = MatchRegisteredFamily(request.Family ?? DefaultFontFamily, request.Style);
            var requested = registered ?? MatchInstalledFamily(request.Family ?? DefaultFontFamily, request.Style);
            if (requested is not null)
                return new(requested, FixedPageFontIssue.None);
            var fallback = request.Family is not null
                ? MatchRegisteredFamily(DefaultFontFamily, request.Style) ?? MatchInstalledFamily(DefaultFontFamily, request.Style) : null;
            return new(fallback ?? SelectFace(SKTypeface.Default, FixedPageFontSource.PlatformDefault),
                request.Family is null ? FixedPageFontIssue.None : FixedPageFontIssue.RequestedFamilyMissing);
        }

        private SelectedFont? MatchInstalledFamily(string family, SKFontStyle style)
        {
            var manager = SKFontManager.Default;
            if (manager.MatchFamily(family, style) is not { } face)
                return null;
            Own(face);
            if (!string.Equals(face.FamilyName, family, StringComparison.OrdinalIgnoreCase))
            {
                _installedFamilies ??= new HashSet<string>(manager.FontFamilies, StringComparer.OrdinalIgnoreCase);
                if (!_installedFamilies.Contains(family))
                    return null;
            }
            return SelectFace(face, FixedPageFontSource.Installed);
        }

        private SelectedFont? MatchRegisteredFamily(string family, SKFontStyle style)
        {
            if (FontAssets.IsDefaultOrEmpty) return null;
            RegisterFontAssets();
            if (!_registeredFonts!.TryGetValue(family, out var faces)) return null;
            return faces.OrderBy(font => font.Typeface.FontStyle.Slant == style.Slant ? 0 : 1)
                .ThenBy(font => Math.Abs(font.Typeface.FontStyle.Weight - style.Weight))
                .ThenBy(font => Math.Abs(font.Typeface.FontStyle.Width - style.Width))
                .ThenBy(font => font.Typeface.FontStyle.Weight).ThenBy(font => font.Typeface.FontStyle.Width)
                .ThenBy(font => font.Typeface.FontStyle.Slant).First();
        }

        internal void RegisterFontAssets()
        {
            if (FontAssets.IsDefaultOrEmpty || _registeredFonts is not null) return;
            const int maximumFontBytes = 24 * 1024 * 1024;
            if (FontAssets.Length > 32 || FontAssets.Any(asset => asset is null || asset.Bytes.IsDefaultOrEmpty ||
                asset.Bytes.Length > maximumFontBytes || asset.CollectionIndex is < 0 or > 255) ||
                FontAssets.Sum(asset => (long)asset.Bytes.Length) > FingerprintByteLimit)
                throw new ArgumentException("字体资源的数量、大小或字体索引超出支持范围。", nameof(FontAssets));

            var fonts = new Dictionary<string, List<SelectedFont>>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in FontAssets)
            {
                token.ThrowIfCancellationRequested();
                using var data = SKData.CreateCopy(asset.Bytes.AsSpan());
                var face = SKTypeface.FromData(data, asset.CollectionIndex);
                if (face is null)
                    throw new ArgumentException("字体资源必须是有效的 OpenType 字体。", nameof(FontAssets));
                Own(face);
                const uint os2Table = 0x4F532F32;
                var metrics = face.GetTableData(os2Table);
                if (metrics is not { Length: >= 10 } || BinaryPrimitives.ReadUInt16BigEndian(metrics.AsSpan(8, 2)) is not (0 or 4 or 8))
                    throw new ArgumentException("字体资源必须允许嵌入以及提取子集。", nameof(FontAssets));
                if (string.IsNullOrWhiteSpace(face.FamilyName))
                    throw new ArgumentException("字体资源没有可用于匹配的字体名称。", nameof(FontAssets));
                if (!fonts.TryGetValue(face.FamilyName, out var faces))
                    fonts.Add(face.FamilyName, faces = []);
                var style = face.FontStyle;
                if (faces.Any(font => font.Typeface.FontStyle.Weight == style.Weight && font.Typeface.FontStyle.Width == style.Width &&
                    font.Typeface.FontStyle.Slant == style.Slant))
                    throw new ArgumentException("相同字体家族和字形样式只能注册一次。", nameof(FontAssets));
                var fingerprint = new FixedPageFontFingerprint(Convert.ToHexString(SHA256.HashData(asset.Bytes.AsSpan())),
                    asset.CollectionIndex, FixedPageFontFingerprintKind.FontFile);
                faces.Add(new SelectedFont(NormalizeArchiveTypeface(face), FixedPageFontSource.RegisteredAsset, fingerprint));
            }
            _registeredFonts = fonts;
        }

        private GlyphFont ResolveGlyphFont(FontRequest request, PrimaryFont primary, float points, string element)
        {
            var missing = MissingScalars(SizedFont(primary.Font, points), element);
            var best = primary.Font;
            if (IsEastAsian(missing[0]))
            {
                if (!_hanFonts.TryGetValue(request, out var han))
                {
                    han = MatchCharacter(primary.Font, request.Style, HanFallbackSample);
                    _hanFonts.Add(request, han);
                }
                Consider(han);
            }
            if (!missing.IsEmpty)
            {
                // Try the characters unsupported by the selected family without depending on previous text or pages.
                foreach (int scalar in MissingScalars(SizedFont(primary.Font, points), element))
                {
                    Consider(MatchCharacter(primary.Font, request.Style, scalar));
                    if (missing.IsEmpty) break;
                }
            }
            var issues = primary.Issues;
            if (best != primary.Font) issues |= FixedPageFontIssue.GlyphFallback;
            if (!missing.IsEmpty) issues |= FixedPageFontIssue.MissingGlyph;
            return new(best, issues, missing);

            void Consider(SelectedFont? candidate)
            {
                if (candidate is null || candidate == best) return;
                var unsupported = MissingScalars(SizedFont(candidate, points), element);
                if (unsupported.Length >= missing.Length) return;
                best = candidate;
                missing = unsupported;
            }
        }

        private SelectedFont? MatchCharacter(SelectedFont primary, SKFontStyle style, int character) =>
            SKFontManager.Default.MatchCharacter(primary.Typeface.FamilyName, style, FontFallbackLanguages, character) is { } match
                ? SelectFace(match, FixedPageFontSource.Installed) : null;

        private static ImmutableArray<int> MissingScalars(SKFont font, string element)
        {
            ImmutableArray<int>.Builder? missing = null;
            foreach (Rune rune in element.EnumerateRunes())
            {
                if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format ||
                    rune.Value is >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF || font.ContainsGlyph(rune.Value))
                    continue;
                (missing ??= ImmutableArray.CreateBuilder<int>()).Add(rune.Value);
            }
            return missing?.ToImmutable() ?? [];
        }

        private SKFont SizedFont(SelectedFont face, float points)
        {
            var key = (face.Typeface, points);
            if (!_fontSizes.TryGetValue(key, out var font))
                _fontSizes.Add(key, font = new SKFont(face.Typeface, points));
            return font;
        }

        private SelectedFont SelectFace(SKTypeface face, FixedPageFontSource source)
        {
            Own(face);
            face = NormalizeArchiveTypeface(face);
            if (!_selectedFonts.TryGetValue((face, source), out var selected))
                _selectedFonts.Add((face, source), selected = new SelectedFont(face, source));
            return selected;
        }

        private void Own(SKTypeface face)
        {
            if (face != SKTypeface.Default) _ownedTypefaces.Add(face);
        }

        private void DisposeFonts()
        {
            foreach (var font in _fontSizes.Values) font.Dispose();
            foreach (var face in _ownedTypefaces) face.Dispose();
        }

        private static FixedPageFontFingerprint? Fingerprint(SKTypeface face)
        {
            using var source = face.OpenStream(out int index);
            if (source is { HasLength: true, Length: > 0 and <= FingerprintByteLimit })
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(65_536);
                try
                {
                    int remaining = source.Length;
                    while (remaining > 0)
                    {
                        int count = source.Read(buffer, Math.Min(buffer.Length, remaining));
                        if (count == 0) break;
                        sha.AppendData(buffer, 0, count);
                        remaining -= count;
                    }
                    if (remaining == 0)
                        return new(Convert.ToHexString(sha.GetHashAndReset()), index, FixedPageFontFingerprintKind.FontFile);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }

            var tags = face.GetTableTags();
            if (tags is not { Length: > 0 }) return null;
            var sizes = tags.Order().Select(tag => (Tag: tag, Length: face.GetTableSize(tag))).ToArray();
            if (sizes.Any(table => table.Length <= 0) || sizes.Sum(table => (long)table.Length) > FingerprintByteLimit)
                return null;
            using var tables = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> header = stackalloc byte[8];
            foreach (var table in sizes)
            {
                if (face.GetTableData(table.Tag) is not { } bytes || bytes.Length != table.Length) return null;
                BinaryPrimitives.WriteUInt32BigEndian(header, table.Tag);
                BinaryPrimitives.WriteInt32BigEndian(header[4..], table.Length);
                tables.AppendData(header);
                tables.AppendData(bytes);
            }
            return new(Convert.ToHexString(tables.GetHashAndReset()), null, FixedPageFontFingerprintKind.FaceTables);
        }

        private readonly record struct FontRequest(string? Family, bool Bold, bool Italic)
        {
            internal SKFontStyle Style => (Bold, Italic) switch
            {
                (true, true) => SKFontStyle.BoldItalic, (true, false) => SKFontStyle.Bold, (false, true) => SKFontStyle.Italic, _ => SKFontStyle.Normal
            };
        }

        private readonly record struct PrimaryFont(SelectedFont Font, FixedPageFontIssue Issues);
        private readonly record struct GlyphFont(SelectedFont Font, FixedPageFontIssue Issues, ImmutableArray<int> Missing);

        private sealed class SelectedFont(SKTypeface typeface, FixedPageFontSource source, FixedPageFontFingerprint? knownFingerprint = null)
        {
            private readonly Dictionary<(FontRequest, FixedPageFontIssue), FixedPageFontUse> _uses = [];
            private readonly Lazy<FixedPageFontFingerprint?> _fingerprint = new(() => knownFingerprint ?? Fingerprint(typeface));
            public SKTypeface Typeface => typeface;

            internal FixedPageFontUse Usage(FontRequest request, FixedPageFontIssue issues)
            {
                if (_uses.TryGetValue((request, issues), out var use)) return use;
                var style = typeface.FontStyle;
                var observed = typeface.IsBold == request.Bold && typeface.IsItalic == request.Italic
                    ? issues : issues | FixedPageFontIssue.StyleSubstituted;
                use = new(request.Family, request.Bold, request.Italic, typeface.FamilyName, typeface.PostScriptName,
                    style.Weight, style.Width, (int)style.Slant, source, _fingerprint.Value, observed, []);
                if (_uses.Count < 256) _uses.Add((request, issues), use);
                return use;
            }
        }
    }
}
