#if WINDOWS
using System.Collections.Immutable;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Jalium.Works.Pdf;

internal static class WindowsPdfOcr
{
    internal static ImmutableArray<PdfOcrLanguage> GetLanguages() =>
        [.. OcrEngine.AvailableRecognizerLanguages.Select(language => new PdfOcrLanguage(language.LanguageTag, language.DisplayName))];

    internal static async Task<PdfOcrPage> RecognizeAsync(FixedPdfPages pages, int pageNumber, string? languageTag,
        PdfOcrRotation rotation, CancellationToken token)
    {
        if (pageNumber < 1 || pageNumber > pages.PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageNumber));
        var bitmapRotation = rotation switch
        {
            PdfOcrRotation.None => BitmapRotation.None,
            PdfOcrRotation.Clockwise90 => BitmapRotation.Clockwise90Degrees,
            PdfOcrRotation.Clockwise180 => BitmapRotation.Clockwise180Degrees,
            PdfOcrRotation.Clockwise270 => BitmapRotation.Clockwise270Degrees,
            _ => throw new ArgumentOutOfRangeException(nameof(rotation))
        };
        if (languageTag is { Length: > 85 })
            throw new ArgumentException("无效的 OCR 语言标记。", nameof(languageTag));
        token.ThrowIfCancellationRequested();
        var engine = string.IsNullOrEmpty(languageTag) ? CreateDefaultEngine()
            : OcrEngine.TryCreateFromLanguage(new Language(languageTag));
        if (engine is null)
            throw new InvalidOperationException("所选语言的 Windows 文字识别组件尚未安装。");
        int maximumSize = checked((int)Math.Min(4096, OcrEngine.MaxImageDimension));
        using var image = await pages.RenderRecognitionAsync(pageNumber - 1, maximumSize, bitmapRotation, token).ConfigureAwait(false);
        var result = await engine.RecognizeAsync(image).AsTask(token).ConfigureAwait(false);
        var lines = ImmutableArray.CreateBuilder<PdfOcrLine>(result.Lines.Count);
        var wordCount = 0;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (lines.Count == 4096 || (wordCount += line.Words.Count) > 65_536)
                throw new InvalidDataException("本页识别结果超过文字预算。");
            if (line.Words.Count == 0) continue;
            var words = ImmutableArray.CreateBuilder<PdfOcrWord>(line.Words.Count);
            var bounds = new PdfAnnotationBox(1, 1, 0, 0);
            foreach (var word in line.Words)
            {
                var box = word.BoundingRect;
                var original = PdfOcrPage.MapToSource(new(
                    Math.Clamp(box.X / image.PixelWidth, 0, 1), Math.Clamp(box.Y / image.PixelHeight, 0, 1),
                    Math.Clamp(box.Right / image.PixelWidth, 0, 1), Math.Clamp(box.Bottom / image.PixelHeight, 0, 1)), rotation);
                bounds = new(Math.Min(bounds.Left, original.Left), Math.Min(bounds.Top, original.Top),
                    Math.Max(bounds.Right, original.Right), Math.Max(bounds.Bottom, original.Bottom));
                words.Add(new(word.Text, original));
            }
            lines.Add(new(line.Text, bounds, words.MoveToImmutable()));
        }
        double? angle = result.TextAngle;
        return new(pageNumber, engine.RecognizerLanguage.LanguageTag, rotation,
            angle is double value && double.IsFinite(value) ? value : null, lines.ToImmutable());
    }

    private static OcrEngine? CreateDefaultEngine()
    {
        if (OcrEngine.TryCreateFromUserProfileLanguages() is { } preferred) return preferred;
        var languages = OcrEngine.AvailableRecognizerLanguages;
        return languages.Count == 0 ? null : OcrEngine.TryCreateFromLanguage(languages[0]);
    }
}
#endif
