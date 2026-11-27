using System.Text;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;

namespace Jalium.Works.Sdk.UI;

internal static partial class WorksClipboardHost
{
    internal static bool HasRichHtml(IDataObject data) => !data.GetDataPresent(DataFormats.FileDrop, autoConvert: false) &&
        !data.GetDataPresent(WorksClipboard.ImageFormat, autoConvert: false) &&
        (data.GetDataPresent(DataFormats.Html, autoConvert: false) || data.GetDataPresent("text/html", autoConvert: false));

    internal static bool RichDropAvailable(DragEventArgs e) =>
        (e.AllowedEffects & DragDropEffects.Copy) != 0 && HasRichHtml(e.Data);

    internal static WorksRichClipboard? ReadRichHtml(IDataObject data)
    {
        if (!HasRichHtml(data)) return null;
        var raw = data.GetData(DataFormats.Html, autoConvert: false) ?? data.GetData("text/html", autoConvert: false);
        string? html = raw switch
        {
            string value => value,
            byte[] { Length: <= 24_000_000 } payload => new UTF8Encoding(false, true).GetString(payload.AsSpan().TrimEnd((byte)0)),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(html)) return null;
        var result = WorksClipboard.ReadHtml(html);
        if (!result.Blocks.IsEmpty) return result;
        // A native bitmap is still available to the ordinary image path for an HTML-only image selection.
        if (HasBitmap(data)) return null;
        throw new InvalidDataException(result.Notices.FirstOrDefault()?.Message ?? "剪贴板中的 HTML 片段没有可粘贴内容。");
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

    internal static WorksTableClipboard? ReadTable(IDataObject data) =>
        Read(data, WorksClipboard.TableFormat) is { } bytes ? WorksClipboard.DecodeTable(bytes.AsSpan().TrimEnd((byte)0)) : null;

    internal static WorksChartClipboard? ReadChart(IDataObject data) =>
        Read(data, WorksClipboard.ChartFormat) is { } bytes ? WorksClipboard.DecodeChart(bytes.AsSpan().TrimEnd((byte)0)) : null;

    private static byte[]? Read(IDataObject data, string format)
    {
        if (!data.GetDataPresent(format, autoConvert: false)) return null;
        return data.GetData(format, autoConvert: false) as byte[] ?? throw new InvalidDataException("无法读取剪贴板中的 Works 对象。");
    }

    internal static async Task<WorksPasteFormatting?> ConfirmAsync(string title, string summary, IEnumerable<WorksPasteNotice> notices)
    {
        string details = string.Join("\n", notices.Select(item => $"• {item.Message}"));
        var result = await new ContentDialog
        {
            Title = title,
            Content = new WorksPasteReview
            {
                Summary = summary,
                Details = details,
                DetailsVisibility = details.Length == 0 ? Visibility.Collapsed : Visibility.Visible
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
