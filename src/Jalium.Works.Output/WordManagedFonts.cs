using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private ManagedWordFonts? _managedWordFonts;

        private static string NotoCjkFamily(string language, Rune scalar) => "Noto Sans CJK " + (language switch
        {
            "zh-HK" or "zh-MO" or "zh-Hant-HK" or "zh-Hant-MO" => "HK",
            "zh-TW" or "zh-Hant" or "zh-Hant-TW" => "TC",
            _ when language.StartsWith("ja", StringComparison.Ordinal) ||
                scalar.Value is >= 0x3040 and <= 0x30ff or >= 0x1b000 and <= 0x1b16f => "JP",
            _ when language.StartsWith("ko", StringComparison.Ordinal) ||
                scalar.Value is >= 0x1100 and <= 0x11ff or >= 0xac00 and <= 0xd7a3 => "KR",
            _ => "SC"
        });

        private sealed class ManagedWordFonts
        {
            private const int MaximumFaces = 32, MaximumFallbackLookups = 256;
            // A regular and bold CJK face can exceed 32 MiB before the PDF fonts are subsetted.
            private const long MaximumSourceBytes = 64L * 1024 * 1024;
            private readonly Dictionary<FontRequest, FontSelection> _requests = [];
            private readonly Dictionary<(FontRequest Request, int Scalar), SelectedManagedFace> _fallbacks = [];
            private readonly Dictionary<InstalledOpenTypeFont, SelectedManagedFace> _faces = [];
            private readonly Dictionary<(ManagedOpenTypeFace Face, float Points), PageTextFont> _sizes = [];
            private readonly CancellationToken _token;
            private readonly Dictionary<string, Dictionary<bool, SelectedManagedFace>>? _registered;
            private readonly LinuxFontIdentity? _linux;
            private readonly bool _allowUnnamedLinuxFallback;
            private string _language = "";
            private long _sourceBytes;

            internal ManagedWordFonts(CancellationToken token) => _token = token;

            private ManagedWordFonts(CancellationToken token, Dictionary<string, Dictionary<bool, SelectedManagedFace>> registered)
                : this(token) => _registered = registered;

            private ManagedWordFonts(CancellationToken token, LinuxFontIdentity linux, bool allowUnnamedFallback) : this(token) =>
                (_linux, _allowUnnamedLinuxFallback) = (linux, allowUnnamedFallback);

            internal bool UsesRegisteredAssets => _registered is not null;

            internal static bool TryCreate(CancellationToken token, ImmutableArray<FixedPageFontAsset> assets,
                [NotNullWhen(true)] out ManagedWordFonts? fonts, bool allowUnnamedLinuxFallback = false, CultureInfo? culture = null)
            {
                fonts = null;
                if (assets.IsDefaultOrEmpty)
                {
                    if (OperatingSystem.IsWindows()) fonts = new(token);
                    else if (LinuxFontIdentity.TryCreate(out var linux)) fonts = new(token, linux, allowUnnamedLinuxFallback);
                    else return false;
                    fonts._language = (culture ?? CultureInfo.CurrentCulture).Name;
                    return true;
                }

                // Explicit asset bytes give us the same face on each Linux path without consulting a font service.
                // An interpreter override can change the previous renderer's grid-fit behavior.
                if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("FREETYPE_PROPERTIES") is not null ||
                    assets.Length > MaximumFaces) return false;
                var faces = new Dictionary<string, Dictionary<bool, SelectedManagedFace>>(StringComparer.OrdinalIgnoreCase);
                long sourceBytes = 0;
                foreach (var asset in assets)
                {
                    token.ThrowIfCancellationRequested();
                    if (asset is null || asset.Bytes.IsDefaultOrEmpty || asset.Bytes.Length > 24 * 1024 * 1024 ||
                        asset.CollectionIndex is < 0 or > 255 || asset.Bytes.Length > MaximumSourceBytes - sourceBytes ||
                        !ManagedOpenTypeFace.TryOpen(asset.Bytes.AsMemory(), asset.CollectionIndex, out var face) ||
                        !face.HasEmbeddingFlags || face.EmbeddingFlags is not (0 or 4 or 8) || face.Italic ||
                        face.Weight is not (400 or 700) || face.Width != 5 || string.IsNullOrWhiteSpace(face.FamilyName) ||
                        !string.Equals(face.LegacyFamilyName, face.FamilyName, StringComparison.Ordinal)) return false;
                    ManagedOpenTypeFace.GridFitMetrics.TryCreate(face, out var gridFit);

                    sourceBytes += asset.Bytes.Length;
                    if (!faces.TryGetValue(face.FamilyName, out var styles)) faces.Add(face.FamilyName, styles = []);
                    var fingerprint = new FixedPageFontFingerprint(Convert.ToHexString(SHA256.HashData(asset.Bytes.AsSpan())),
                        asset.CollectionIndex, FixedPageFontFingerprintKind.FontFile);
                    if (!styles.TryAdd(face.Weight == 700,
                        new(face, face.FamilyName, fingerprint, gridFit, FixedPageFontSource.RegisteredAsset))) return false;
                }
                fonts = new(token, faces);
                return true;
            }

            internal PageTextFont Resolve(FontRequest request, float points, string element, FixedPageFontCollector? usage,
                bool shaping)
            {
                if (_registered is not null || _linux is { UsesSystemDirectories: false })
                    foreach (var rune in element.EnumerateRunes())
                        if (IsEastAsian(rune.Value) || IsChineseLayoutCharacter(rune)) throw new ManagedWordFontUnavailableException();
                if (_registered is not null)
                {
                    if (request.Italic || !_registered.TryGetValue(request.Family ?? DefaultFontFamily, out var styles) ||
                        !styles.TryGetValue(request.Bold, out var asset)) throw new ManagedWordFontUnavailableException();
                    return ResolveSize(asset, points, request, FixedPageFontIssue.None, usage, shaping);
                }
                if (_linux is not null)
                {
                    if (!_requests.TryGetValue(request, out var selection))
                        _requests.Add(request, selection = ResolveLinuxRequest(_linux, request));
                    if (_linux.UsesSystemDirectories && Rune.TryGetRuneAt(element, 0, out var missing) &&
                        missing.Utf16SequenceLength == element.Length && selection.Face.Face.FindGlyph(missing.Value) == 0 &&
                        (IsEastAsian(missing.Value) || IsChineseLayoutCharacter(missing)) &&
                        ResolveLinuxCjkFallback(_linux, request, missing) is { } fallback)
                        return ResolveSize(fallback, points, request, selection.Issues | FixedPageFontIssue.GlyphFallback, usage, shaping);
                    return ResolveSize(selection.Face, points, request, selection.Issues, usage, shaping, selection.Source);
                }

                if (!OperatingSystem.IsWindows()) throw new ManagedWordFontUnavailableException();
                if (!_requests.TryGetValue(request, out var windows))
                {
                    _token.ThrowIfCancellationRequested();
                    var catalog = InstalledOpenTypeFontCatalog.Shared;
                    if (!catalog.IsComplete) throw new ManagedWordFontUnavailableException();
                    string family = request.Family ?? DefaultFontFamily;
                    var match = catalog.Match(family, request.Bold, request.Italic);
                    if (match is null || !match.IsExactFamily || !match.IsExactStyle || match.IsAmbiguous)
                        throw new ManagedWordFontUnavailableException();
                    if (!WindowsFontIdentity.Matches(family, request.Bold, request.Italic, match.Font, out var resolvedFamily))
                        throw new ManagedWordFontUnavailableException();
                    _requests.Add(request, windows = new(OpenFace(match.Font, resolvedFamily)));
                }

                var primary = windows.Face;
                var selected = primary;
                if (Rune.TryGetRuneAt(element, 0, out var scalar) && scalar.Utf16SequenceLength == element.Length &&
                    primary.Face.FindGlyph(scalar.Value) == 0 && (IsEastAsian(scalar.Value) || IsChineseLayoutCharacter(scalar)))
                {
                    if (IsEastAsian(scalar.Value))
                        selected = ResolveFallback(request, primary.Family, new Rune(HanFallbackSample));
                    if (selected.Face.FindGlyph(scalar.Value) == 0)
                        selected = ResolveFallback(request, primary.Family, scalar);
                    if (selected.Face.FindGlyph(scalar.Value) == 0 || selected == primary)
                        throw new ManagedWordFontUnavailableException();
                }

                return ResolveSize(selected, points, request,
                    selected != primary ? FixedPageFontIssue.GlyphFallback : FixedPageFontIssue.None, usage, shaping);
            }

            private FontSelection ResolveLinuxRequest(LinuxFontIdentity identity, FontRequest request)
            {
                _token.ThrowIfCancellationRequested();
                string requested = request.Family ?? DefaultFontFamily;
                var candidate = identity.Match(requested, request.Bold, request.Italic);
                var issues = FixedPageFontIssue.None;
                FixedPageFontSource? source = null;
                if (candidate is null && identity.UsesSystemDirectories && !identity.Contains(requested))
                {
                    if (request.Family is not null)
                    {
                        issues = FixedPageFontIssue.RequestedFamilyMissing;
                        candidate = identity.Match(DefaultFontFamily, request.Bold, request.Italic);
                        if (candidate is null && identity.Contains(DefaultFontFamily)) throw new ManagedWordFontUnavailableException();
                    }
                    if (candidate is null)
                    {
                        candidate = identity.MatchPlatformDefault(request.Bold, request.Italic) ?? identity.MatchPlatformDefault();
                        source = FixedPageFontSource.PlatformDefault;
                    }
                }
                else if (candidate is null && _allowUnnamedLinuxFallback && request.Family is null)
                {
                    candidate = identity.MatchSingleFamilyFallback(DefaultFontFamily, request.Bold);
                    issues = FixedPageFontIssue.GlyphFallback;
                }
                if (candidate is null) throw new ManagedWordFontUnavailableException();
                return new(OpenFace(candidate, candidate.FamilyName, linux: true), issues, source);
            }

            private SelectedManagedFace? ResolveLinuxCjkFallback(LinuxFontIdentity identity, FontRequest request, Rune scalar)
            {
                string family = NotoCjkFamily(_language, scalar);
                var candidate = identity.Match(family, request.Bold, request.Italic) ??
                    identity.Match(family, request.Bold, italic: false);
                if (candidate is null || !candidate.HasScalableOutlines) return null;
                var fallback = OpenFace(candidate, candidate.FamilyName, linux: true);
                return fallback.Face.FindGlyph(scalar.Value) == 0 ? null : fallback;
            }

            private PageTextFont ResolveSize(SelectedManagedFace selection, float points, FontRequest request, FixedPageFontIssue issues,
                FixedPageFontCollector? usage, bool shaping, FixedPageFontSource? source = null)
            {
                bool linux = _registered is not null || _linux is not null;
                if (linux && selection.GridFit is null && !shaping && !selection.Face.CanReadCffOutlines)
                    throw new ManagedWordFontUnavailableException();
                var key = (selection.Face, points);
                if (!_sizes.TryGetValue(key, out var font))
                {
                    ManagedOpenTypeFont? managed;
                    bool supported = selection.GridFit is { } gridFit
                        ? ManagedOpenTypeFont.TryCreateForLinuxLayout(gridFit, points, out managed)
                        : linux && selection.Face.CanReadCffOutlines
                            ? ManagedOpenTypeFont.TryCreateForLinuxCffLayout(selection.Face, points, out managed)
                        : linux ? ManagedOpenTypeFont.TryCreate(selection.Face, points, out managed)
                        : ManagedOpenTypeFont.TryCreateForWindowsLayout(selection.Face, points, out managed);
                    if (!supported || managed is null) throw new ManagedWordFontUnavailableException();
                    _sizes.Add(key, font = new ManagedPageTextFont(managed));
                }
                if (usage is not null) usage.Record(selection.Usage(request, issues, source), []);
                return font;
            }

            private readonly record struct FontSelection(SelectedManagedFace Face, FixedPageFontIssue Issues = FixedPageFontIssue.None,
                FixedPageFontSource? Source = null);

            [SupportedOSPlatform("windows")]
            private SelectedManagedFace ResolveFallback(FontRequest request, string family, Rune scalar)
            {
                var key = (request, scalar.Value);
                if (_fallbacks.TryGetValue(key, out var selection)) return selection;
                _token.ThrowIfCancellationRequested();
                if (_fallbacks.Count == MaximumFallbackLookups ||
                    !WindowsFontIdentity.TryMapFallback(family, request.Bold, request.Italic, FontFallbackLanguages[0], scalar, out var mapped) ||
                    mapped.Scale != 1 || mapped.Simulations != 0 || mapped.Weight != (request.Bold ? 700 : 400) ||
                    mapped.Width != 5 || mapped.Style != (request.Italic ? 2 : 0) ||
                    InstalledOpenTypeFontCatalog.Shared.FindWindowsFace(mapped.Path, mapped.CollectionIndex) is not { } candidate ||
                    candidate.Weight != mapped.Weight || candidate.Width != mapped.Width || candidate.Italic != request.Italic)
                    throw new ManagedWordFontUnavailableException();
                selection = OpenFace(candidate, mapped.Family);
                _fallbacks.Add(key, selection);
                return selection;
            }

            private SelectedManagedFace OpenFace(InstalledOpenTypeFont candidate, string family, bool linux = false)
            {
                if (_faces.TryGetValue(candidate, out var selection))
                {
                    if (selection.Family != family) throw new ManagedWordFontUnavailableException();
                    return selection;
                }
                if (!candidate.HasScalableOutlines || candidate.IsVariable || !candidate.HasEmbeddingFlags ||
                    _faces.Count >= MaximumFaces || candidate.SourceLength > MaximumSourceBytes - _sourceBytes ||
                    !candidate.TryOpen(out var face, out var fingerprint))
                    throw new ManagedWordFontUnavailableException();
                ManagedOpenTypeFace.GridFitMetrics? gridFit = null;
                if (linux) ManagedOpenTypeFace.GridFitMetrics.TryCreate(face, out gridFit);
                _faces.Add(candidate, selection = new(face, family, fingerprint, gridFit));
                _sourceBytes += candidate.SourceLength;
                return selection;
            }

            private sealed class SelectedManagedFace(ManagedOpenTypeFace face, string family, FixedPageFontFingerprint? fingerprint,
                ManagedOpenTypeFace.GridFitMetrics? gridFit = null, FixedPageFontSource source = FixedPageFontSource.Installed)
            {
                private readonly Dictionary<(FontRequest Request, FixedPageFontIssue Issues, FixedPageFontSource Source), FixedPageFontUse> _uses = [];
                internal ManagedOpenTypeFace Face { get; } = face;
                internal string Family { get; } = family;
                internal ManagedOpenTypeFace.GridFitMetrics? GridFit { get; } = gridFit;

                internal FixedPageFontUse Usage(FontRequest request, FixedPageFontIssue issues, FixedPageFontSource? sourceOverride)
                {
                    var usedSource = sourceOverride ?? source;
                    var key = (request, issues, usedSource);
                    if (!_uses.TryGetValue(key, out var use))
                    {
                        if (Face.Italic != request.Italic || (Face.Weight >= 700) != request.Bold)
                            issues |= FixedPageFontIssue.StyleSubstituted;
                        use = new(request.Family, request.Bold, request.Italic, Family, Face.PostScriptName,
                            Face.Weight, Face.Width, Face.Italic ? 1 : 0, usedSource, fingerprint, issues, []);
                        _uses.Add(key, use);
                    }
                    return use;
                }
            }
        }
    }
}
