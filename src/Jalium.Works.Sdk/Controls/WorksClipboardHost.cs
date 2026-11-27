using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;

namespace Jalium.Works.Sdk.UI;

internal static partial class WorksClipboardHost
{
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
