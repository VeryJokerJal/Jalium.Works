using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private sealed class FixedPageFontResolver(CancellationToken token, ImmutableArray<FixedPageFontAsset> assets,
            CultureInfo? culture, TextFontTable? fontTable)
        {
            private const int MaximumFaces = 64;
            private const long MaximumFontBytes = 128L * 1024 * 1024;
            private readonly string _language = (culture ?? CultureInfo.CurrentCulture).Name;
            private readonly InstalledOpenTypeFontCatalog _catalog =
                LinuxFontIdentity.TryCreate(out var identity) ? identity.Catalog : InstalledOpenTypeFontCatalog.Shared;
            private readonly Dictionary<FontRequest, FontChoice> _primary = [];
            private readonly Dictionary<(FontRequest Request, string Element), FontChoice> _glyphs = [];
            private readonly Dictionary<InstalledOpenTypeFont, SelectedFace?> _installed = [];
            private readonly Dictionary<(SelectedFace Face, float Points), PageTextFont> _sizes = [];
            private readonly Dictionary<string, TextDocumentFont>? _documentFonts =
                fontTable?.Families.ToDictionary(font => font.Family, StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<TextEmbeddedFont, SelectedFace?> _embedded = [];
            private Dictionary<string, List<SelectedFace>>? _registered;
            private long _sourceBytes;

            internal void RegisterFontAssets()
            {
                if (assets.IsDefaultOrEmpty || _registered is not null) return;
                if (assets.Length > 32 || assets.Any(asset => asset is null || asset.Bytes.IsDefaultOrEmpty ||
                    asset.Bytes.Length > 24 * 1024 * 1024 || asset.CollectionIndex is < 0 or > 255) ||
                    assets.Sum(asset => (long)asset.Bytes.Length) > 64L * 1024 * 1024)
                    throw new ArgumentException("字体资源的数量、大小或字体索引超出支持范围。", nameof(FontAssets));

                var registered = new Dictionary<string, List<SelectedFace>>(StringComparer.OrdinalIgnoreCase);
                foreach (var asset in assets)
                {
                    token.ThrowIfCancellationRequested();
                    if (!ManagedOpenTypeFace.TryOpen(asset.Bytes.AsMemory(), asset.CollectionIndex, out var face))
                        throw new ArgumentException("字体资源必须是有效的 OpenType 字体。", nameof(FontAssets));
                    if (!face.HasEmbeddingFlags || face.EmbeddingFlags is not (0 or 4 or 8))
                        throw new ArgumentException("字体资源必须允许嵌入以及提取子集。", nameof(FontAssets));
                    if (!CanUse(face))
                        throw new ArgumentException("字体资源必须提供受支持的静态 OpenType 轮廓和字体名称。", nameof(FontAssets));
                    if (!registered.TryGetValue(face.FamilyName, out var family)) registered.Add(face.FamilyName, family = []);
                    if (family.Any(item => item.Face.Italic == face.Italic && item.Face.Weight == face.Weight && item.Face.Width == face.Width))
                        throw new ArgumentException("相同字体家族和字形样式只能注册一次。", nameof(FontAssets));
                    var fingerprint = new FixedPageFontFingerprint(Convert.ToHexString(SHA256.HashData(asset.Bytes.AsSpan())),
                        asset.CollectionIndex, FixedPageFontFingerprintKind.FontFile);
                    family.Add(new(face, fingerprint, FixedPageFontSource.RegisteredAsset));
                }
                _registered = registered;
            }

            internal PageTextFont Resolve(FontRequest request, float points, string element, FixedPageFontCollector? usage)
            {
                token.ThrowIfCancellationRequested();
                if (!_primary.TryGetValue(request, out var primary))
                    _primary.Add(request, primary = SelectPrimary(request));
                var choice = primary;
                if (!_glyphs.TryGetValue((request, element), out choice))
                {
                    choice = SelectGlyphs(request, primary, element);
                    if (_glyphs.Count < 4096) _glyphs.Add((request, element), choice);
                }
                var selection = choice.Face;
                if (usage is not null)
                {
                    var face = selection.Face;
                    var issues = choice.Issues;
                    if (face.Italic != request.Italic || (face.Weight >= 700) != request.Bold || face.Width != 5)
                        issues |= FixedPageFontIssue.StyleSubstituted;
                    usage.Record(new(request.Family, request.Bold, request.Italic, face.FamilyName, face.PostScriptName,
                        face.Weight, face.Width, face.Italic ? 1 : 0, selection.Source, selection.Fingerprint, issues, []), choice.Missing);
                }
                if (!_sizes.TryGetValue((selection, points), out var font))
                {
                    if (!ManagedOpenTypeFont.TryCreateForFixedPage(selection.Face, points, selection.GridFit, out var sized))
                        throw new NotSupportedException("固定版式文字的字号或字体度量超出支持范围。");
                    _sizes.Add((selection, points), font = new ManagedPageTextFont(sized));
                }
                return font;
            }

            private FontChoice SelectPrimary(FontRequest request)
            {
                string family = request.Family ?? DefaultFontFamily;
                if (Match(family, request) is { } match) return new(match, FixedPageFontIssue.None, []);
                var issues = request.Family is null ? FixedPageFontIssue.None : FixedPageFontIssue.RequestedFamilyMissing;
                if (_documentFonts?.GetValueOrDefault(family)?.AlternateName is { } alternate &&
                    Match(alternate, request) is { } replacement)
                    return new(replacement, issues | FixedPageFontIssue.ConfiguredSubstitution, []);
                if (request.Family is not null && Match(DefaultFontFamily, request) is { } defaultFamily)
                    return new(defaultFamily, issues, []);
                var fallback = Open(_catalog.Match(null, request.Bold, request.Italic)?.Font) ??
                    Open(_catalog.Match(null, false, false)?.Font);
                if (fallback is null && _registered?.Values.FirstOrDefault()?.FirstOrDefault() is { } registered)
                    return new(registered, issues, []);
                if (fallback is null)
                    throw new NotSupportedException("固定版式输出需要已安装或已注册的静态 OpenType 字体。");
                return new(fallback with { Source = FixedPageFontSource.PlatformDefault }, issues, []);
            }

            private FontChoice SelectGlyphs(FontRequest request, FontChoice primary, string element)
            {
                var missing = Missing(primary.Face.Face, element);
                if (missing.IsEmpty) return primary;
                var best = primary.Face;
                foreach (int scalar in missing)
                {
                    var rune = new Rune(scalar);
                    if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.OtherNotAssigned) continue;
                    if (OperatingSystem.IsWindows() && WindowsFontIdentity.TryMapFallback(primary.Face.Face.FamilyName,
                        request.Bold, request.Italic, _language.Length == 0 ? "zh-CN" : _language, rune, out var mapped))
                        Consider(Open(_catalog.FindWindowsFace(mapped.Path, mapped.CollectionIndex)));
                    if (missing.IsEmpty) break;
                    foreach (string family in FallbackFamilies(rune, _language))
                    {
                        Consider(Match(family, request));
                        if (missing.IsEmpty) break;
                    }
                    if (missing.IsEmpty) break;
                }
                var issues = primary.Issues;
                if (best != primary.Face) issues |= FixedPageFontIssue.GlyphFallback;
                if (!missing.IsEmpty) issues |= FixedPageFontIssue.MissingGlyph;
                return new(best, issues, missing);

                void Consider(SelectedFace? candidate)
                {
                    if (candidate is null || candidate == best) return;
                    var unsupported = Missing(candidate.Face, element);
                    if (unsupported.Length >= missing.Length) return;
                    best = candidate;
                    missing = unsupported;
                }
            }

            private SelectedFace? Match(string family, FontRequest request)
            {
                RegisterFontAssets();
                if (_registered?.TryGetValue(family, out var faces) == true)
                    return faces.MinBy(font => (font.Face.Italic != request.Italic, Math.Abs(font.Face.Width - 5),
                        Math.Abs(font.Face.Weight - (request.Bold ? 700 : 400))));
                if (_documentFonts?.GetValueOrDefault(family) is { } declared)
                    foreach (var font in declared.Faces.OrderBy(font => Score(font.Style, request)))
                        if (OpenEmbedded(font) is { } selected) return selected;
                return Open(_catalog.Match(family, request.Bold, request.Italic)?.Font);
            }

            private static int Score(TextFontFaceStyle style, FontRequest request)
            {
                bool italic = style is TextFontFaceStyle.Italic or TextFontFaceStyle.BoldItalic;
                bool bold = style is TextFontFaceStyle.Bold or TextFontFaceStyle.BoldItalic;
                return (italic == request.Italic ? 0 : 2) + (bold == request.Bold ? 0 : 1);
            }

            private SelectedFace? OpenEmbedded(TextEmbeddedFont font)
            {
                if (_embedded.TryGetValue(font, out var cached)) return cached;
                token.ThrowIfCancellationRequested();
                SelectedFace? chosen = null;
                if (ManagedOpenTypeFace.TryOpen(font.Bytes.AsMemory(), 0, out var face) && CanUse(face))
                {
                    var fingerprint = new FixedPageFontFingerprint(Convert.ToHexString(SHA256.HashData(font.Bytes.AsSpan())),
                        0, FixedPageFontFingerprintKind.FontFile);
                    chosen = new(face, fingerprint, FixedPageFontSource.EmbeddedDocument);
                }
                _embedded.Add(font, chosen);
                return chosen;
            }

            private SelectedFace? Open(InstalledOpenTypeFont? candidate)
            {
                if (candidate is null) return null;
                if (_installed.TryGetValue(candidate, out var cached)) return cached;
                if (_installed.Count >= MaximumFaces) return null;
                SelectedFace? selected = null;
                if (candidate.HasScalableOutlines && !candidate.IsVariable && candidate.SourceLength <= MaximumFontBytes - _sourceBytes &&
                    candidate.TryOpen(out var face, out var fingerprint) && CanUse(face))
                {
                    selected = new(face, fingerprint, FixedPageFontSource.Installed);
                    _sourceBytes += candidate.SourceLength;
                }
                _installed.Add(candidate, selected);
                return selected;
            }

            private static ImmutableArray<int> Missing(ManagedOpenTypeFace face, string element)
            {
                ImmutableArray<int>.Builder? missing = null;
                foreach (var rune in element.EnumerateRunes())
                    if (!ManagedOpenTypeFont.IsNonPrintingScalar(rune) && face.FindGlyph(rune.Value) == 0)
                        (missing ??= ImmutableArray.CreateBuilder<int>()).Add(rune.Value);
                return missing?.ToImmutable() ?? [];
            }

            private static IEnumerable<string> FallbackFamilies(Rune rune, string language)
            {
                if (IsEastAsian(rune.Value) || IsChineseLayoutCharacter(rune))
                {
                    yield return NotoCjkFamily(language, rune);
                    yield return "Microsoft YaHei";
                    yield return "PingFang SC";
                    yield return "WenQuanYi Zen Hei";
                }
                var specific = ScriptGroup(rune.ToString()) switch
                {
                    0x0600 => "Noto Sans Arabic",
                    0x0590 => "Noto Sans Hebrew",
                    0x0900 => "Noto Sans Devanagari",
                    0x0980 => "Noto Sans Bengali",
                    0x0A00 => "Noto Sans Gurmukhi",
                    0x0A80 => "Noto Sans Gujarati",
                    0x0B80 => "Noto Sans Tamil",
                    0x0E00 => "Noto Sans Thai",
                    0x0E80 => "Noto Sans Lao",
                    _ => null
                };
                if (specific is not null) yield return specific;
                yield return "Cambria Math";
                yield return "Segoe UI Symbol";
                yield return "DejaVu Sans";
                yield return "Noto Sans Symbols 2";
                yield return "Noto Sans Math";
            }

            private readonly record struct FontChoice(SelectedFace Face, FixedPageFontIssue Issues, ImmutableArray<int> Missing);

            private sealed record SelectedFace(ManagedOpenTypeFace Face, FixedPageFontFingerprint Fingerprint, FixedPageFontSource Source)
            {
                internal ManagedOpenTypeFace.GridFitMetrics? GridFit { get; } =
                    OperatingSystem.IsLinux() && ManagedOpenTypeFace.GridFitMetrics.TryCreate(Face, out var fit) ? fit : null;
            }
        }
    }

    private static bool CanUse(ManagedOpenTypeFace face)
    {
        if (string.IsNullOrWhiteSpace(face.FamilyName) || !ManagedOpenTypeFont.TryCreateForFixedPage(face, 12, null, out _))
            return false;
        try { _ = new NativePdfFont(face); return true; }
        catch (NotSupportedException) { return false; }
    }
}
