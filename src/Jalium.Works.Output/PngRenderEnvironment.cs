using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>The render settings, full page dimensions, font evidence and emitted RGBA pixel digest of a PNG.</summary>
public sealed record PngRenderEnvironment(string LayoutVersion, string RendererVersion, string RuntimeIdentifier,
    FixedPageSettings Settings, double PageWidth, double PageHeight, string FontManifestSha256, bool FontManifestComplete,
    ImmutableArray<FixedPageFontUse> Fonts, string PixelSha256)
{
    /// <summary>Compares the settings and measured results of two renders with complete font evidence.</summary>
    public bool Matches(PngRenderEnvironment other) => other is not null &&
        FontManifestComplete && other.FontManifestComplete && LayoutVersion == other.LayoutVersion &&
        RendererVersion == other.RendererVersion && RuntimeIdentifier == other.RuntimeIdentifier &&
        Settings.CultureName == other.Settings.CultureName && Settings.TimeZoneId == other.Settings.TimeZoneId &&
        Settings.CalculationTime.EqualsExact(other.Settings.CalculationTime) && Settings.WorksheetSource == other.Settings.WorksheetSource &&
        PageWidth == other.PageWidth && PageHeight == other.PageHeight &&
        FontManifestSha256 == other.FontManifestSha256 && PixelSha256 == other.PixelSha256;
}

public sealed record PngPageRenderReport(PngPageReceipt Image, PngRenderEnvironment Environment);

public static partial class DocumentOutput
{
    /// <summary>Renders one PNG and records the effective settings, fonts and uncompressed RGBA pixels.</summary>
    public static async Task<PngPageRenderReport> RenderPagePngWithEnvironmentAsync(DocumentSnapshot snapshot, Stream output,
        PngPageOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        options ??= new();
        var culture = CultureInfo.GetCultureInfo(options.CultureName ?? CultureInfo.CurrentCulture.Name);
        var instant = (options.CalculationTime ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var settings = new FixedPageSettings(instant, culture.Name, TimeZoneInfo.Utc.Id) { WorksheetSource = options.WorksheetSource };

        using var pixels = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var page = await RenderPagePngCoreAsync(snapshot, output, options with { CalculationTime = instant, CultureName = culture.Name },
            null, pixels, cancellationToken).ConfigureAwait(false);
        var fonts = page.FontUsage?.Snapshot() ?? [];
        var manifest = JsonSerializer.SerializeToUtf8Bytes(fonts, FixedPageEnvironmentJson.Default.FontManifest);
        var environment = new PngRenderEnvironment("works-page-png-layout-1", page.RendererVersion,
            RuntimeInformation.RuntimeIdentifier, settings, page.Width, page.Height, Convert.ToHexString(SHA256.HashData(manifest)),
            (page.FontUsage?.IsComplete ?? true) && fonts.All(font => font.Fingerprint is not null), fonts,
            Convert.ToHexString(pixels.GetHashAndReset()));
        return new(page.Image, environment);
    }
}
