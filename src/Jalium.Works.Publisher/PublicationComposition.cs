using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Publisher;

public static partial class PublisherSdk
{
    /// <summary>Creates a fixed-layout, record-major proof. The source template and its images are never modified.</summary>
    public static PublicationProof Compose(PublicationTemplate template, ImmutableArray<PublicationRecord> records,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var locations = CheckLayout(template);
        if (records.IsDefaultOrEmpty || records.Length > MaximumRecords || records.Length * template.Pages.Length > MaximumPages)
            throw new InvalidDataException("需要至少一条记录，每批最多生成 500 页。");
        int perRecord = template.Pages.Sum(page => page.Frames.Length + template.Master.Length +
            (template.CropMarks ? 8 : 0)) + 2 * template.Spreads.Length;
        if (perRecord * records.Length > 30_000)
            throw new InvalidDataException("合并后超过 30,000 个版面对象，请分批处理。");

        var fields = template.Fields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
        var pages = ImmutableArray.CreateBuilder<PublicationPageMap>();
        var slides = ImmutableArray.CreateBuilder<Slide>();
        var runs = ImmutableArray.CreateBuilder<PublicationTextRun>();
        var issues = ImmutableArray.CreateBuilder<PublicationIssue>();
        var images = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        var checkedImages = new Dictionary<Guid, bool>();
        using var measure = new DocumentOutput.SlideTextInspector(token);
        int inputLength = 0, outputLength = 0, work = 0;
        double bleed = template.Bleed;
        if (bleed == 0)
            issues.Add(new("PUB-NO-BLEED", PublicationSeverity.Warning, "成品没有出血，满版印刷前请与印厂确认。"));
        for (int row = 1; row <= records.Length; row++)
        {
            token.ThrowIfCancellationRequested();
            if (records[row - 1]?.Values is not { Count: <= 64 } source)
                throw new InvalidDataException($"第 {row} 条记录无效。");
            var data = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in source)
            {
                if (!ValidKey(key) || !ValidText(value) || !data.TryAdd(key, value) ||
                    (inputLength += value.Length) > MaximumDataLength)
                    throw new InvalidDataException($"第 {row} 条记录的字段、内容或总长度无效。");
            }
            foreach (var field in template.Fields)
            {
                if (!field.Required || !string.IsNullOrWhiteSpace(data.GetValueOrDefault(field.Name))) continue;
                bool placed = locations.TryGetValue(field.Name, out var location);
                int? page = placed ? slides.Count + location.Page : null;
                string where = placed ? $"第 {row} 条 · 第 {page} 页" : $"第 {row} 条记录";
                issues.Add(new("PUB-FIELD", PublicationSeverity.Error, $"{where}缺少「{field.Name}」。",
                    row, page, location.FrameId));
            }
            var flowing = new Dictionary<string, Story>(StringComparer.Ordinal);
            for (int page = 1; page <= template.Pages.Length; page++)
            {
                token.ThrowIfCancellationRequested();
                var layout = template.Pages[page - 1];
                int number = slides.Count + 1;
                var objects = ImmutableArray.CreateBuilder<SlideObject>();
                foreach (var item in template.Master) Place(item);
                foreach (var spread in template.Spreads)
                    if (page == spread.LeftPage || page == spread.LeftPage + 1)
                        Place(spread.Artwork, page == spread.LeftPage ? 0 : template.Width);
                foreach (var item in layout.Frames) Place(item);
                if (template.CropMarks) AddMarks(template, objects);
                var slide = new Slide(Guid.NewGuid(), template.Paper, objects.ToImmutable())
                {
                    ReadingOrder = [.. objects.Where(item => !item.IsDecorative).Select(item => item.Id)]
                };
                slides.Add(slide);
                pages.Add(new(number, row, page, layout.Name));

                void Place(PublicationFrame frame, double? origin = null)
                {
                    token.ThrowIfCancellationRequested();
                    var (bounds, crop) = Geometry(template, frame, origin);
                    var id = Guid.NewGuid();
                    switch (frame.Kind)
                    {
                        case PublicationFrameKind.Text:
                        {
                            var story = flowing.Remove(frame.Id, out var prior) ? prior :
                                new Story(frame.Id, Bind(frame.Text, data, fields), 0);
                            var text = story.Value[story.Start..];
                            if ((outputLength += text.Length) > 4_000_000)
                                throw new InvalidDataException("本批文字过长，请减少记录或链接框数量。");
                            var shape = new SlideObject(id, SlideObjectKind.Text, bounds, text, frame.PointSize,
                                frame.Ink, Bold: frame.Bold, Alignment: frame.Alignment)
                            {
                                Name = frame.Id, TextBox = new(Fit: SlideTextFit.None, LatinFont: frame.Typeface, EastAsianFont: frame.Typeface)
                            };
                            int count = text.Length;
                            if (text.Length != 0 && Overflows(shape))
                            {
                                count = FitPrefix(shape, Overflows);
                                if (frame.NextFrame is null)
                                    Problem("PUB-OVERFLOW", $"「{frame.Id}」放不下全部文字，请缩短内容或增加链接框。");
                                else
                                    shape = shape with { Text = text[..count] };
                            }
                            if (frame.NextFrame is { } next)
                                flowing.Add(next, story with { Start = story.Start + count });
                            runs.Add(new(row, number, frame.Id, id, story.Id, story.Start, count, text.Length - count));
                            if (shape.Text.Length != 0 && (frame.X < 0 || frame.Y < 0 ||
                                frame.X + frame.Width > template.Width || frame.Y + frame.Height > template.Height))
                                Problem("PUB-TRIM", $"「{frame.Id}」的文字框进入出血区域。", PublicationSeverity.Warning);
                            objects.Add(shape);
                            break;
                        }
                        case PublicationFrameKind.Image:
                        {
                            if (frame.AssetId is not { } assetId || !template.Images.TryGetValue(assetId, out var asset))
                            {
                                Problem("PUB-MISSING-IMAGE", $"「{frame.Id}」缺少图片。");
                                return;
                            }
                            if (!checkedImages.TryGetValue(assetId, out bool valid))
                            {
                                try { RasterAssetDecoder.Decode(asset); valid = true; }
                                catch (Exception error) when (error is InvalidDataException or NotSupportedException or ArgumentException)
                                { valid = false; }
                                checkedImages.Add(assetId, valid);
                            }
                            if (!valid) { Problem("PUB-IMAGE", $"「{frame.Id}」的图片无法解码。"); return; }
                            images[assetId] = asset;
                            double dpi = Math.Min(asset.PixelWidth * 25.4 / frame.Width, asset.PixelHeight * 25.4 / frame.Height);
                            if (dpi < 300)
                                Problem("PUB-DPI", $"「{frame.Id}」有效分辨率为 {dpi:F0} ppi，低于 300 ppi。", PublicationSeverity.Warning);
                            if (string.IsNullOrWhiteSpace(frame.AlternateText))
                                Problem("PUB-ALT", $"「{frame.Id}」没有替代文字。", PublicationSeverity.Warning);
                            objects.Add(new(id, SlideObjectKind.Image, bounds, AssetId: assetId, Crop: crop,
                                AlternateText: frame.AlternateText) { Name = frame.Id });
                            break;
                        }
                        default:
                            objects.Add(new(id, frame.Kind == PublicationFrameKind.Rectangle ? SlideObjectKind.Rectangle :
                                SlideObjectKind.Ellipse, bounds, Fill: frame.Ink) { Name = frame.Id, IsDecorative = true });
                            break;
                    }

                    void Problem(string code, string text, PublicationSeverity severity = PublicationSeverity.Error) =>
                        issues.Add(new(code, severity, $"第 {row} 条 · 第 {number} 页，{text}", row, number, frame.Id));
                }
            }
        }

        var document = new PresentationDocument(Guid.NewGuid(), slides.ToImmutable(),
            Pt(template.Width + 2 * bleed), Pt(template.Height + 2 * bleed)) { Assets = images.ToImmutable() };
        DocumentValidation.Validate(document);
        return new(template, document, pages.ToImmutable(), runs.ToImmutable(), issues.ToImmutable());

        bool Overflows(SlideObject item)
        {
            if ((work += item.Text.Length + 1) > 12_000_000)
                throw new InvalidDataException("本批排版量过大，请分批处理。");
            return measure.Overflows(item);
        }
    }

    private sealed record Story(string Id, string Value, int Start);

    internal static int FitPrefix(SlideObject shape, Func<SlideObject, bool> overflows)
    {
        int[] starts = StringInfo.ParseCombiningCharacters(shape.Text);
        int low = 0, high = starts.Length;
        while (low + 1 < high)
        {
            int middle = (low + high) / 2;
            if (overflows(shape with { Text = shape.Text[..starts[middle]] })) high = middle;
            else low = middle;
        }
        int original = low;
        while (low > 0 && EastAsianLineBreaks.Prohibited(shape.Text[starts[low - 1]], shape.Text[starts[low]])) low--;
        int count = low > 0 && low != original && !overflows(shape with { Text = shape.Text[..starts[low]] })
            ? starts[low] : starts[original];
        // Keep a word together where possible. Do not discard a space or split a grapheme.
        if (count != 0 && char.IsAsciiLetterOrDigit(shape.Text[count]) && char.IsAsciiLetterOrDigit(shape.Text[count - 1]))
        {
            int start = count;
            while (start > 0 && char.IsAsciiLetterOrDigit(shape.Text[start - 1])) start--;
            if (start > 0 && !overflows(shape with { Text = shape.Text[..start] })) count = start;
        }
        return count;
    }

    private static (LogicalBounds Bounds, ImageCrop? Crop) Geometry(PublicationTemplate template,
        PublicationFrame frame, double? origin)
    {
        double x = frame.X, width = frame.Width, bleed = template.Bleed;
        ImageCrop? crop = null;
        if (origin is { } pageStart)
        {
            double left = Math.Max(x, pageStart - bleed);
            double right = Math.Min(x + frame.Width, pageStart + template.Width + bleed);
            if (frame.Kind == PublicationFrameKind.Image)
                crop = new((left - x) / frame.Width, 0, (x + frame.Width - right) / frame.Width, 0);
            x = left - pageStart;
            width = right - left;
        }
        return (new(Pt(x + bleed), Pt(frame.Y + bleed), Pt(width), Pt(frame.Height)), crop);
    }

    private static void AddMarks(PublicationTemplate template, ImmutableArray<SlideObject>.Builder objects)
    {
        double b = template.Bleed, length = b - 1;
        foreach (bool left in new[] { true, false })
        foreach (bool top in new[] { true, false })
        {
            double x = b + (left ? 0 : template.Width), y = b + (top ? 0 : template.Height);
            Mark(left ? .25 : x + .75, y - .04, length, .08);
            Mark(x - .04, top ? .25 : y + .75, .08, length);
        }

        void Mark(double x, double y, double w, double h) => objects.Add(
            new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(Pt(x), Pt(y), Pt(w), Pt(h)), Fill: "#141414")
            { Name = "裁切标记", IsDecorative = true });
    }
}
