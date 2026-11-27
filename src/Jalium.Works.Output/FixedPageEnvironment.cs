using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkiaSharp;
using PdfFile = UglyToad.PdfPig.PdfDocument;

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
        const string layoutVersion = "works-fixed-page-3";
        string rendererVersion = typeof(SKCanvas).Assembly.GetName().Version!.ToString();
        var fonts = fontUsage.Snapshot();
        var fontManifest = JsonSerializer.SerializeToUtf8Bytes(fonts, FixedPageEnvironmentJson.Default.FontManifest);
        using var pdf = PdfFile.Open(artifact.Bytes);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var buffer = new MemoryStream(8192);
        using var data = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        data.Write(pdf.NumberOfPages);
        for (int index = 1; index <= pdf.NumberOfPages; index++)
        {
            token.ThrowIfCancellationRequested();
            var page = pdf.GetPage(index);
            var letters = page.Letters;
            data.Write(page.Width);
            data.Write(page.Height);
            data.Write(letters.Count);
            for (int letterIndex = 0; letterIndex < letters.Count; letterIndex++)
            {
                if ((letterIndex & 255) == 0)
                {
                    token.ThrowIfCancellationRequested();
                    Append();
                }
                var letter = letters[letterIndex];
                data.Write(letter.Value);
                data.Write(letter.StartBaseLine.X);
                data.Write(letter.StartBaseLine.Y);
                data.Write(letter.EndBaseLine.X);
                data.Write(letter.EndBaseLine.Y);
                data.Write(letter.Width);
            }
        }
        Append();
        return new(layoutVersion, rendererVersion, RuntimeInformation.RuntimeIdentifier,
            settings with { FontAssets = default }, pdf.NumberOfPages, Convert.ToHexString(hash.GetHashAndReset()),
            Convert.ToHexString(SHA256.HashData(fontManifest)), fontUsage.IsComplete, fonts);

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
