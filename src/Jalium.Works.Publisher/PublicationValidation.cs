using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Publisher;

public static partial class PublisherSdk
{
    private const double PointsPerMm = 72 / 25.4;
    private static double Pt(double millimetres) => millimetres * PointsPerMm;
    private static bool Rgb(string color) => color is { Length: 7 } && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit);

    public static void Validate(PublicationTemplate template) => CheckLayout(template);

    private static Dictionary<string, (int Page, string FrameId)> CheckLayout(PublicationTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!ValidKey(template.Name) || !Enum.IsDefined(template.Kind) || !Rgb(template.Paper) ||
            template.Width is not (>= 25.4 and <= 1200) || template.Height is not (>= 25.4 and <= 1200) ||
            template.Bleed is not (>= 0 and <= 15) || template.CropMarks && template.Bleed < 3)
            throw new InvalidDataException("检查模板名称、纸色和成品尺寸。裁切标记至少需要 3 毫米出血。");
        if (template.Pages.IsDefaultOrEmpty || template.Pages.Length > 64 || template.Fields.IsDefault || template.Fields.Length > 64 ||
            template.Master.IsDefault || template.Spreads.IsDefault || template.Spreads.Length > 64 || template.Images is not { Count: <= 128 })
            throw new InvalidDataException("模板最多包含 64 页、64 个字段、64 个跨页对象和 128 张图片。");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in template.Fields)
            if (field is null || !ValidKey(field.Name) || !fields.Add(field.Name) || !ValidText(field.Sample))
                throw new InvalidDataException("模板字段名称重复或示例值无效。");
        long imageBytes = 0;
        foreach (var (id, asset) in template.Images)
        {
            if (asset is null || id != asset.Id || asset.Bytes.IsDefaultOrEmpty ||
                (imageBytes += asset.Bytes.Length) > RasterAsset.MaximumTotalBytes)
                throw new InvalidDataException("模板图片无效或总容量超过 64 MB。");
            asset.Validate();
        }

        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var waiting = new HashSet<string>(StringComparer.Ordinal);
        var locations = new Dictionary<string, (int, string)>(StringComparer.Ordinal);
        int totalFrames = 0, totalText = 0, pageNumber = 1;
        if (template.Master.Length > 128) throw new InvalidDataException("每张母版最多放置 128 个对象。");
        foreach (var frame in template.Master) Check(frame, master: true);
        foreach (var spread in template.Spreads)
        {
            if (spread is null || spread.LeftPage < 1 || spread.LeftPage >= template.Pages.Length ||
                spread.Artwork is not { Kind: PublicationFrameKind.Image or PublicationFrameKind.Rectangle } artwork ||
                artwork.X >= template.Width || artwork.X + artwork.Width <= template.Width)
                throw new InvalidDataException("跨页图片或色带需要横跨两个相邻页面。");
            Check(artwork, spread: true);
        }
        foreach (var page in template.Pages)
        {
            if (page is null || !ValidKey(page.Name) || page.Frames.IsDefault || page.Frames.Length > 256)
                throw new InvalidDataException("请检查页面名称，每页最多放置 256 个对象。");
            foreach (var frame in page.Frames) Check(frame);
            pageNumber++;
        }
        if (waiting.Count != 0) throw new InvalidDataException("链接文本框缺少后续框，或未按阅读顺序排列。");

        return locations;

        void Check(PublicationFrame frame, bool master = false, bool spread = false)
        {
            if (frame is null || !ValidKey(frame.Id) || !identifiers.Add(frame.Id) || !Enum.IsDefined(frame.Kind))
                throw new InvalidDataException("版面对象需要唯一的有效标识。");
            double edge = template.Bleed;
            if (!double.IsFinite(frame.X) || !double.IsFinite(frame.Y) || !(frame.Width > 0 && frame.Height > 0) ||
                frame.X < -edge || frame.Y < -edge || frame.X + frame.Width > (spread ? 2 : 1) * template.Width + edge + 1e-6 ||
                frame.Y + frame.Height > template.Height + edge + 1e-6 || !Rgb(frame.Ink))
                throw new InvalidDataException($"对象「{frame.Id}」的颜色或位置超出版面范围。");
            if (!ValidText(frame.Text) || !ValidText(frame.AlternateText) || frame.AlternateText.Length > 4096 ||
                !Enum.IsDefined(frame.Alignment) || frame.PointSize is not (>= 1 and <= 400) ||
                frame.Typeface is not null && !ValidKey(frame.Typeface) ||
                (frame.Kind == PublicationFrameKind.Image) != frame.AssetId.HasValue ||
                frame.Kind != PublicationFrameKind.Text && (frame.Text.Length != 0 || frame.NextFrame is not null))
                throw new InvalidDataException($"对象「{frame.Id}」的文字或图片设置无效。");
            if (++totalFrames > 4096 || (totalText += frame.Text.Length) > MaximumDataLength)
                throw new InvalidDataException("模板内容超过处理上限。");
            if (waiting.Remove(frame.Id) && (frame.Kind != PublicationFrameKind.Text || frame.Text.Length != 0))
                throw new InvalidDataException("后续链接框只能接收前一框流入的正文。");
            if (frame.NextFrame is { } id && (master || !ValidKey(id) || identifiers.Contains(id) || !waiting.Add(id)))
                throw new InvalidDataException("链接文本框必须按阅读顺序单向连接，不能指向母版或合并多个来源。");
            if (frame.Kind == PublicationFrameKind.Text)
                Bind(frame.Text, ImmutableDictionary<string, string>.Empty, fields,
                    name => locations.TryAdd(name, (pageNumber, frame.Id)));
        }
    }
}
