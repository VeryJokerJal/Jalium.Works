using System.Text;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

internal static partial class WorksClipboardHost
{
    private static readonly string[] HtmlFormats = [DataFormats.Html, "text/html"];
    private static readonly string[] RtfFormats = [DataFormats.Rtf, "text/rtf", "application/rtf"];

    internal static bool HasRichText(IDataObject data) => !data.GetDataPresent(DataFormats.FileDrop, autoConvert: false) &&
        !data.GetDataPresent(WorksClipboard.ImageFormat, autoConvert: false) &&
        (HtmlFormats.Any(format => data.GetDataPresent(format, autoConvert: false)) ||
            RtfFormats.Any(format => data.GetDataPresent(format, autoConvert: false)));

    internal static bool RichDropAvailable(DragEventArgs e) =>
        (e.AllowedEffects & DragDropEffects.Copy) != 0 && HasRichText(e.Data);

    internal static WorksRichClipboard? ReadRichText(IDataObject data, bool nativeClipboard = false)
    {
        if (!HasRichText(data)) return null;
        var html = Find(HtmlFormats) switch
        {
            string value => value,
            byte[] { Length: <= 24_000_000 } payload => new UTF8Encoding(false, true).GetString(payload.AsSpan().TrimEnd((byte)0)),
            _ => null
        };
        WorksRichClipboard? htmlContent = string.IsNullOrWhiteSpace(html) ? null : WorksClipboard.ReadHtml(html);
        if (htmlContent is { Blocks.IsEmpty: false }) return htmlContent;

        var raw = Find(RtfFormats);
        if (nativeClipboard && OperatingSystem.IsWindows() && raw is string)
            raw = ReadNativeRtfBytes() ?? raw;
        var bytes = raw switch
        {
            byte[] payload => payload,
            string contents when contents.Length <= WorksClipboard.MaximumRtfClipboardBytes => Encoding.UTF8.GetBytes(contents),
            MemoryStream stream when stream.Length <= WorksClipboard.MaximumRtfClipboardBytes => stream.ToArray(),
            _ => null
        };
        WorksRichClipboard? rtfContent = bytes is { Length: > 0 } ? WorksClipboard.ReadRtf(bytes) : null;
        if (rtfContent is { Blocks.IsEmpty: false }) return rtfContent;
        if (HasBitmap(data)) return null;
        if (htmlContent is null && rtfContent is null) return null;
        throw new InvalidDataException((rtfContent ?? htmlContent)!.Notices.FirstOrDefault()?.Message ?? "剪贴板没有可粘贴的富文本内容。");

        object? Find(string[] formats)
        {
            foreach (var format in formats)
                if (data.GetData(format, autoConvert: false) is { } value) return value;
            return null;
        }
    }

    internal static string RichSummary(WorksRichClipboard source)
    {
        int paragraphs = source.Blocks.Count(block => block is WorksRichParagraph);
        int tables = source.Blocks.Count(block => block is WorksRichTable);
        return $"包含 {paragraphs} 个正文段落、{tables} 张表格和 {source.Assets.Count} 个图片资源。";
    }

    internal static void CopyTable(WorksTableClipboard table)
    {
        var data = new DataObject();
        data.SetData(WorksClipboard.TableFormat, WorksClipboard.EncodeTable(table), autoConvert: false);
        data.SetData(DataFormats.UnicodeText, WorksClipboard.TableText(table));
        data.SetData(DataFormats.Html, WorksClipboard.TableHtml(table));
        Clipboard.SetDataObject(data, copy: true);
    }

    internal static void CopyChart(WorksChartClipboard chart)
    {
        var data = new DataObject();
        data.SetData(WorksClipboard.ChartFormat, WorksClipboard.EncodeChart(chart), autoConvert: false);
        data.SetData(DataFormats.UnicodeText, WorksClipboard.ChartText(chart));
        Clipboard.SetDataObject(data, copy: true);
    }

    internal static void CopyShape(WorksShapeClipboard shape)
    {
        var data = new DataObject();
        data.SetData(WorksClipboard.ShapeFormat, WorksClipboard.EncodeShape(shape), autoConvert: false);
        var text = WorksClipboard.ShapeText(shape);
        if (text.Length != 0) data.SetData(DataFormats.UnicodeText, text);
        Clipboard.SetDataObject(data, copy: true);
    }

    internal static WorksTableClipboard? ReadTable(IDataObject data) =>
        Read(data, WorksClipboard.TableFormat) is { } bytes ? WorksClipboard.DecodeTable(bytes.AsSpan().TrimEnd((byte)0)) : null;

    internal static WorksChartClipboard? ReadChart(IDataObject data) =>
        Read(data, WorksClipboard.ChartFormat) is { } bytes ? WorksClipboard.DecodeChart(bytes.AsSpan().TrimEnd((byte)0)) : null;

    internal static WorksShapeClipboard? ReadShape(IDataObject data) =>
        Read(data, WorksClipboard.ShapeFormat) is { } bytes ? WorksClipboard.DecodeShape(bytes.AsSpan().TrimEnd((byte)0)) : null;

    private static byte[]? Read(IDataObject data, string format)
    {
        if (!data.GetDataPresent(format, autoConvert: false)) return null;
        return data.GetData(format, autoConvert: false) as byte[] ?? throw new InvalidDataException("无法读取剪贴板中的 Works 对象。");
    }

    internal static async Task<WorksPasteFormatting?> ConfirmAsync(string title, string summary, IEnumerable<WorksPasteNotice> notices,
        SlideChart? chartPreview = null, TextFigureNode? shapePreview = null)
    {
        string details = string.Join("\n", notices.Select(item => $"• {item.Message}"));
        var result = await new ContentDialog
        {
            Title = title,
            Content = new WorksPasteReview
            {
                Summary = summary,
                Details = details,
                DetailsVisibility = details.Length == 0 ? Visibility.Collapsed : Visibility.Visible,
                ChartPreview = chartPreview,
                ShapePreview = shapePreview
            },
            PrimaryButtonText = "保留源格式",
            SecondaryButtonText = "匹配目标格式",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        }.ShowAsync();
        return result switch
        {
            ContentDialogResult.Primary => WorksPasteFormatting.KeepSource,
            ContentDialogResult.Secondary => WorksPasteFormatting.MatchDestination,
            _ => null
        };
    }
}
