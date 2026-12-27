using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>Process ink coverages from 0 to 1, supplied by the print provider.</summary>
public readonly record struct CmykInk(double Cyan, double Magenta, double Yellow, double Black)
{
    internal void Validate()
    {
        if (!(Cyan is >= 0 and <= 1 && Magenta is >= 0 and <= 1 && Yellow is >= 0 and <= 1 && Black is >= 0 and <= 1))
            throw new ArgumentException("CMYK 墨量须在 0 到 100% 之间。");
    }

    /// <summary>Simple subtractive preview without a press ICC profile.</summary>
    public SrgbColor ApproximateSrgb()
    {
        Validate();
        double paper = 255 * (1 - Black);
        return new(Channel(Cyan), Channel(Magenta), Channel(Yellow));
        byte Channel(double coverage) => (byte)Math.Round(paper * (1 - coverage), MidpointRounding.AwayFromZero);
    }
}

/// <summary>Maps an exact solid RGB value to either a process recipe or a full-tint named ink.</summary>
public sealed record PdfInkMapping(SrgbColor Source, CmykInk? Process = null, string? SpotName = null);

/// <summary>Existing artwork fills the media and bleed boxes. The trim box is inset in points.</summary>
public readonly record struct PdfBleed(double Left, double Top, double Right, double Bottom)
{
    public static PdfBleed Millimeters(double uniform)
    {
        double points = uniform * 72 / 25.4;
        return new(points, points, points, points);
    }
}

public enum PdfSpotPolicy { KeepSeparation, ConvertToSrgb, Reject }
public enum PdfInkDisposition { Unused, ProcessCmyk, Separation, ConvertedToSrgb }
public sealed record PdfPressOptions
{
    public ImmutableArray<PdfInkMapping> Inks { get; init; } = [];
    public PdfSpotPolicy SpotPolicy { get; init; } = PdfSpotPolicy.KeepSeparation;
    public bool Grayscale { get; init; }
    public PdfBleed Bleed { get; init; }
    public int MinimumImageDpi { get; init; } = 300;
}

public sealed record PdfInkResult(PdfInkMapping Mapping, PdfInkDisposition Disposition, int PaintCount, SrgbColor Preview);
public sealed record PdfPressPage(int Number, double MediaWidth, double MediaHeight, double TrimWidth, double TrimHeight);
public sealed record PdfPressNotice(string Code, string Message, int? Page = null);

/// <summary>Evidence from one completed PDF. Page dimensions use points. Image resolution includes placement transforms.</summary>
public sealed record PdfPressReport(string PdfVersion, string RgbProfile, PdfPressOptions Options,
    ImmutableArray<PdfPressPage> Pages, ImmutableArray<PdfInkResult> Inks, int UnmappedPaintCount, int ImagePlacements,
    double? LowestImageDpi, int Gradients, bool UsesTransparency, ImmutableArray<FixedPageFontUse> Fonts,
    bool FontManifestComplete, ImmutableArray<PdfPressNotice> Notices);

/// <summary>The exact bytes reviewed by the caller. Saving does not repeat layout or reevaluate formulas.</summary>
public sealed record PdfPressResult(PdfArtifact Pdf, PdfPressReport Report)
{
    public Task SaveAsync(string path, bool overwrite = false, CancellationToken cancellationToken = default) =>
        AtomicFile.WriteAsync(path, Pdf.Bytes, overwrite, cancellationToken);
}

public static partial class DocumentOutput
{
    /// <summary>Returns up to 32 candidate solid colors from the first 4,096 style values.
    /// Only the rendered report establishes whether a color is actually painted.</summary>
    public static ImmutableArray<SrgbColor> GetPressColorSamples(DocumentSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var colors = ImmutableArray.CreateBuilder<SrgbColor>();
        foreach (var candidate in Candidates(snapshot.Document).Take(4096))
        {
            if (SrgbColor.TryParse(candidate, out var ink) && ink.Alpha == 255 && !colors.Contains(ink)) colors.Add(ink);
            if (colors.Count == 32) break;
        }
        return colors.ToImmutable();

        static IEnumerable<string?> Candidates(OfficeDocument document)
        {
            switch (document)
            {
                case PresentationDocument slides:
                    foreach (var slide in slides.Slides.Where(slide => !slide.Hidden))
                    {
                        foreach (var item in SlideObjectTree.All(slide.Objects).Where(item => !item.Hidden))
                        {
                            yield return item.Fill;
                            yield return item.Stroke;
                            if (item.Text.Length > 0) yield return item.Color;
                        }
                        yield return slide.Background;
                    }
                    break;
                case TextDocument text:
                    foreach (var run in text.Paragraphs.SelectMany(p => p.Runs)) yield return run.Format.Color;
                    yield return text.PageBackgroundColor;
                    break;
                case WorkbookDocument book:
                    foreach (var cell in book.Sheets.SelectMany(sheet => sheet.Cells.Values))
                    {
                        yield return cell.Style?.Fill;
                        yield return cell.Style?.Color;
                    }
                    break;
            }
        }
    }

    /// <summary>Renders Office pages and returns the ink, bleed, font and image report before writing any file.
    /// Unmapped RGB colors, images and gradients use the embedded sRGB profile. Does not certify PDF/X.</summary>
    public static Task<PdfPressResult> RenderPressPdfAsync(DocumentSnapshot snapshot, string title, PdfPressOptions options,
        FixedPageSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);
        if (snapshot.Document is not (TextDocument or WorkbookDocument or PresentationDocument))
            throw new NotSupportedException("印前输出支持文字文档、工作簿和演示文稿。");
        settings ??= FixedPageSettings.Capture();
        var culture = settings.GetCulture();
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var job = new PdfPressJob(options);
            var fonts = new FixedPageFontCollector();
            using var renderer = new PageRenderer(snapshot, cancellationToken, settings.CalculationTime, culture: culture)
            {
                FontUsage = fonts, FontAssets = settings.FontAssets, WorksheetSource = settings.WorksheetSource
            };
            if (!settings.FontAssets.IsDefaultOrEmpty) renderer.RegisterFontAssets();
            var artifact = renderer.CreateFixedPagePdf(title, archival: false, press: job);
            return new PdfPressResult(artifact, job.Report(fonts));
        }, cancellationToken);
    }
}
