using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Output;

/// <summary>Inputs that affect formatted cell values and time-dependent formulas during fixed-page rendering.</summary>
public sealed record FixedPageSettings(DateTimeOffset CalculationTime, string CultureName, string TimeZoneId)
{
    /// <summary>Optional render-only OpenType assets. The report retains their fingerprints.</summary>
    [JsonIgnore]
    public ImmutableArray<FixedPageFontAsset> FontAssets { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetPrintSource? WorksheetSource { get; init; }

    public static FixedPageSettings Capture() =>
        new(DateTimeOffset.Now, CultureInfo.CurrentCulture.Name, TimeZoneInfo.Local.Id);

    internal CultureInfo GetCulture()
    {
        if (CultureName is null || CultureName.Length > 128 ||
            string.IsNullOrWhiteSpace(TimeZoneId) || TimeZoneId.Length > 128 ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(TimeZoneId, out var zone) ||
            zone.GetUtcOffset(CalculationTime) != CalculationTime.Offset)
            throw new ArgumentException("排版区域、时区或计算时间无效。", nameof(FixedPageSettings));
        return CultureInfo.GetCultureInfo(CultureName);
    }
}

/// <summary>File fields supplied to worksheet headers and footers. The directory is optional.</summary>
public sealed record WorksheetPrintSource(string FileName, string Directory = "")
{
    public static WorksheetPrintSource FromPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        int separator = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        return new(path[(separator + 1)..], path[..(separator + 1)]);
    }
}

/// <summary>Records the actual fonts, calculation settings and page/text geometry of a generated PDF.</summary>
public sealed record FixedPageEnvironment(
    string LayoutVersion, string RendererVersion, string RuntimeIdentifier, FixedPageSettings Settings,
    int PageCount, string LayoutSha256, string FontManifestSha256, bool FontManifestComplete,
    ImmutableArray<FixedPageFontUse> Fonts)
{
    /// <summary>Compares the settings and measured render results required to replay a fixed-page export.</summary>
    public bool Matches(FixedPageEnvironment other) =>
        FontManifestComplete && other.FontManifestComplete &&
        LayoutVersion == other.LayoutVersion && RendererVersion == other.RendererVersion &&
        RuntimeIdentifier == other.RuntimeIdentifier && Settings.CultureName == other.Settings.CultureName &&
        Settings.TimeZoneId == other.Settings.TimeZoneId &&
        Settings.CalculationTime.EqualsExact(other.Settings.CalculationTime) &&
        Settings.WorksheetSource == other.Settings.WorksheetSource &&
        PageCount == other.PageCount && LayoutSha256 == other.LayoutSha256 &&
        FontManifestSha256 == other.FontManifestSha256;
}

public static partial class DocumentOutput
{
    internal static FixedPageEnvironment DescribePdf(PdfArtifact artifact, FixedPageSettings settings,
        FixedPageFontCollector fontUsage, CancellationToken token)
    {
        // Change the layout version when a renderer change invalidates the replay contract.
        string layoutVersion = "works-fixed-page-3";
        string rendererVersion = artifact.RendererVersion ?? FixedPageDrawingVersion;
        var fonts = fontUsage.Snapshot();
        var fontManifest = JsonSerializer.SerializeToUtf8Bytes(fonts, FixedPageEnvironmentJson.Default.FontManifest);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var buffer = new MemoryStream(8192);
        using var data = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        int pageCount = artifact.PageCount;
        if (artifact.GraphicsPageSize is { } size)
        {
            data.Write(pageCount);
            for (int index = 0; index < pageCount; index++)
            {
                token.ThrowIfCancellationRequested();
                data.Write(size.Width);
                data.Write(size.Height);
                data.Write(0);
            }
        }
        else if (artifact.WordGeometry is { } word)
        {
            data.Write(pageCount);
            foreach (var page in word)
            {
                token.ThrowIfCancellationRequested();
                data.Write(page.Width);
                data.Write(page.Height);
                data.Write(page.Glyphs.Count);
                for (int index = 0; index < page.Glyphs.Count; index++)
                {
                    if ((index & 255) == 0)
                    {
                        token.ThrowIfCancellationRequested();
                        Append();
                    }
                    var glyph = page.Glyphs[index];
                    data.Write(glyph.Value);
                    data.Write(glyph.X);
                    data.Write(glyph.Baseline);
                    data.Write(glyph.X + glyph.Advance);
                    data.Write(glyph.Baseline);
                    data.Write(glyph.Advance);
                }
            }
        }
        else if (artifact.RendererVersion == ManagedWorksheetPdfVersion &&
            (NativePdfStructure.TryReadLayoutPages(artifact.Bytes, pageCount, out var worksheet, token) && worksheet.Length == pageCount ||
             NativePdfStructure.TryReadFixedPageReplayPages(artifact.Bytes, pageCount, out worksheet, token)))
            WriteNativeLayout(worksheet, presentationReplay: false);
        else if (artifact.RendererVersion == ManagedPresentationPdfVersion &&
            NativePdfStructure.TryReadFixedPageReplayPages(artifact.Bytes, pageCount, out var presentation, token))
            WriteNativeLayout(presentation, presentationReplay: true);
        else if (NativePdfStructure.TryReadUnclippedTextPages(artifact.Bytes, pageCount, out var compatibility, token) &&
            compatibility.Length == pageCount)
        {
            // Compatibility-rendered PDFs now hash the first-party reader's Unicode and advances.
            layoutVersion = "works-fixed-page-4";
            WriteNativeLayout(compatibility, presentationReplay: false);
        }
        else throw new InvalidDataException("无法读取生成 PDF 的版式与文字坐标。");
        Append();
        return new(layoutVersion, rendererVersion, RuntimeInformation.RuntimeIdentifier,
            settings with { FontAssets = default }, pageCount, Convert.ToHexString(hash.GetHashAndReset()),
            Convert.ToHexString(SHA256.HashData(fontManifest)), fontUsage.IsComplete, fonts);

        void WriteNativeLayout(ImmutableArray<NativePdfTextSearchPage> pages, bool presentationReplay)
        {
            data.Write(pageCount);
            foreach (var page in pages)
            {
                token.ThrowIfCancellationRequested();
                var box = page.Frame.MediaBox;
                data.Write(box.Right - box.Left);
                data.Write(box.Top - box.Bottom);
                var glyphs = page.Glyphs as IReadOnlyList<NativePdfTextGlyph> ?? page.Glyphs.ToArray();
                data.Write(glyphs.Count);
                for (int index = 0; index < glyphs.Count; index++)
                {
                    if ((index & 255) == 0)
                    {
                        token.ThrowIfCancellationRequested();
                        Append();
                    }
                    var glyph = glyphs[index];
                    data.Write(glyph.Value);
                    data.Write(glyph.Start.X);
                    data.Write(glyph.Start.Y);
                    data.Write(glyph.End.X);
                    data.Write(glyph.End.Y);
                    double dx = glyph.End.X - glyph.Start.X, dy = glyph.End.Y - glyph.Start.Y;
                    data.Write(presentationReplay ? Math.Sqrt(dx * dx + dy * dy) : double.Hypot(dx, dy));
                }
            }
        }
        void Append()
        {
            hash.AppendData(buffer.GetBuffer(), 0, (int)buffer.Length);
            buffer.SetLength(0);
        }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ImmutableArray<FixedPageFontUse>), TypeInfoPropertyName = "FontManifest")]
internal sealed partial class FixedPageEnvironmentJson : JsonSerializerContext;
