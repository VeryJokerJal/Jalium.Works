using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

[Flags]
public enum FixedPageFontIssue
{
    None = 0, RequestedFamilyMissing = 1, StyleSubstituted = 2, GlyphFallback = 4, MissingGlyph = 8, ConfiguredSubstitution = 16
}

public enum FixedPageFontSource { Installed, PlatformDefault, RegisteredAsset, EmbeddedDocument }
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
        private static readonly string[] FontFallbackLanguages = ["zh-CN"];
        private FixedPageFontResolver? _fixedPageFonts;
        internal FixedPageFontCollector? FontUsage { get; set; }
        internal ImmutableArray<FixedPageFontAsset> FontAssets { private get; init; }

        private PageTextFont Font(TextPiece style, string element, bool shaping = false)
        {
            var request = new FontRequest(string.IsNullOrWhiteSpace(style.Family) ? null : style.Family, style.Bold, style.Italic);
            return _managedWordFonts is { } managed
                ? managed.Resolve(request, style.Points, element, FontUsage, shaping)
                : FixedPageFonts.Resolve(request, style.Points, element, FontUsage);
        }

        internal void RegisterFontAssets()
        {
            if (!FontAssets.IsDefaultOrEmpty) FixedPageFonts.RegisterFontAssets();
        }

        private FixedPageFontResolver FixedPageFonts => _fixedPageFonts ??=
            new(token, FontAssets, culture, (sourceSnapshot?.Document as TextDocument)?.FontTable);

        private readonly record struct FontRequest(string? Family, bool Bold, bool Italic);
    }
}
