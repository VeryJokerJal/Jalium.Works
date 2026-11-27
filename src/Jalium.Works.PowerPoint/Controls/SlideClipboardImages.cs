using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private bool _pastingImages;
    private bool CanPasteObjects => !_pastingImages && !_reviewingClipboard && CanEdit && CurrentSlide is not null;
    private SlideObject? RasterPicture => SelectedObject is { Kind: SlideObjectKind.Image, Visual: null, AssetId: not null } image ? image : null;

    private async void PasteRequested(object? sender, EventArgs e)
    {
        if (!CanPasteObjects) return;
        try
        {
            if (Clipboard.GetDataObject() is not { } data) return;
            if (data.GetDataPresent(WorksClipboard.ChartFormat, autoConvert: false))
                await PasteChartAsync(data);
            else if (WorksClipboardHost.ReadImages(data, preferPlainText: true) is { } input)
                await PasteImagesAsync(input, null);
            else if (data.GetData(DataFormats.UnicodeText) is string { Length: > 0 } text)
                PasteCanvasText(text);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
    }

    private void PictureDragOver(object sender, DragEventArgs e)
    {
        if (CanPasteObjects && _stage?.ImageDropPosition(e) is not null && WorksClipboardHost.ImageDropAvailable(e))
            WorksClipboardHost.AcceptImageDrop(e);
    }

    private async void PictureDrop(object sender, DragEventArgs e)
    {
        if (!CanPasteObjects || _stage?.ImageDropPosition(e) is not { } point || !WorksClipboardHost.ImageDropAvailable(e)) return;
        WorksClipboardHost.AcceptImageDrop(e);
        try
        {
            if (WorksClipboardHost.ReadImages(e.Data) is { } input)
                await PasteImagesAsync(input, point);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
    }

    private async Task PasteImagesAsync(WorksImageInput input, (double X, double Y)? position)
    {
        if (!CanPasteObjects || !TryCommitInput() || Session is not { } session || CurrentSlide is not { } slide) return;
        _pastingImages = true;
        try
        {
            var snapshot = session.Snapshot;
            if (snapshot.Document is not PresentationDocument deck) return;
            var images = await input.ReadAsync();
            if (!ReferenceEquals(Session, session) || CurrentSlide?.Id != slide.Id)
                throw new InvalidOperationException("目标幻灯片已更改。请选择位置后重试。");
            var edit = PowerPointSdk.ImagePasteEdit(deck, slide.Id, images, position, out var ids);
            var previous = (_picked, _selection);
            _picked = ids[0];
            _selection = ids.ToImmutableHashSet();
            try { session.Execute(EditCommand.Create(snapshot, edit, "Desktop")); }
            catch
            {
                (_picked, _selection) = previous;
                throw;
            }
            SetStatus($"已插入 {images.Length} 张幻灯片图片");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
        finally { _pastingImages = false; }
    }

    private void PasteCanvasText(string text)
    {
        if (!TryCommitInput() || CurrentSlide is not { } slide || _document is not { } deck) return;
        if (text.Length > 65_535) throw new InvalidDataException("剪贴板文字超出单个文本框的容量。");
        string content = System.Xml.XmlConvert.VerifyXmlChars(text.ReplaceLineEndings("\n"));
        var bounds = new LogicalBounds(deck.Width * .22, deck.Height * .34, deck.Width * .56, deck.Height * .32);
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, bounds, content, Math.Clamp(deck.Height / 20, 10, 48));
        Guid? previous = _picked;
        _picked = item.Id;
        if (!ChangeSlide(slide with { Objects = slide.Objects.Add(item) })) _picked = previous;
    }

    private void CopyPictureRequested(object? sender, EventArgs e) => CopyPicture();

    private void CopyPicture()
    {
        if (RasterPicture is not { AssetId: { } id } shape || _document is not { } deck ||
            !deck.Assets.TryGetValue(id, out var asset)) return;
        try
        {
            WorksClipboardHost.CopyImage(new(asset, shape.AlternateText, shape.Crop, shape.Rotation % 360));
            SetStatus("已复制幻灯片图片");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
    }

    private void ImagePasteError(Exception error)
    {
        SetStatus(error.Message);
        Report?.Invoke(error.Message);
    }
}
