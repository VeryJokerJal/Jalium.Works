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
            else if (WorksClipboardHost.ReadShape(data) is { } shape)
                await PasteShapeAsync(shape);
            else if (WorksClipboardHost.ReadTable(data) is { } table)
                await PasteTableClipboardAsync(table, null);
            else if (WorksClipboardHost.ReadRichText(data, nativeClipboard: true) is { } rich)
                await PasteRichClipboardAsync(rich, null);
            else if (WorksClipboardHost.ReadImages(data, preferPlainText: true) is { } input)
                await PasteImagesAsync(input, null);
            else if (data.GetData(DataFormats.UnicodeText) is string { Length: > 0 } text)
                PasteCanvasText(text);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
    }

    private void PictureDragOver(object sender, DragEventArgs e)
    {
        if (!CanPasteObjects || (e.AllowedEffects & DragDropEffects.Copy) == 0 || _stage?.ImageDropPosition(e) is null) return;
        if (e.Data.GetDataPresent(WorksClipboard.TableFormat, autoConvert: false)) WorksClipboardHost.AcceptPasteDrop(e, "粘贴表格");
        else if (WorksClipboardHost.RichDropAvailable(e)) WorksClipboardHost.AcceptPasteDrop(e, "粘贴富文本");
        else if (WorksClipboardHost.ImageDropAvailable(e)) WorksClipboardHost.AcceptPasteDrop(e, "插入图片");
    }

    private async void PictureDrop(object sender, DragEventArgs e)
    {
        if (!CanPasteObjects || (e.AllowedEffects & DragDropEffects.Copy) == 0 || _stage?.ImageDropPosition(e) is not { } point) return;
        bool table = e.Data.GetDataPresent(WorksClipboard.TableFormat, autoConvert: false);
        bool rich = !table && WorksClipboardHost.RichDropAvailable(e);
        if (!table && !rich && !WorksClipboardHost.ImageDropAvailable(e)) return;
        WorksClipboardHost.AcceptPasteDrop(e, table ? "粘贴表格" : rich ? "粘贴富文本" : "插入图片");
        try
        {
            if (table && WorksClipboardHost.ReadTable(e.Data) is { } source)
                await PasteTableClipboardAsync(source, point);
            else if (rich && WorksClipboardHost.ReadRichText(e.Data) is { } content)
                await PasteRichClipboardAsync(content, point);
            else if (WorksClipboardHost.ReadImages(e.Data) is { } input)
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

    private async Task PasteTableClipboardAsync(WorksTableClipboard source, (double X, double Y)? position)
    {
        if (!CanPasteObjects || !TryCommitInput() || Session is not { } session || CurrentSlide is not { } slide) return;
        _reviewingClipboard = true;
        try
        {
            var preview = PowerPointSdk.PreviewPasteTable(session.Snapshot, slide.Id, source);
            var choice = await WorksClipboardHost.ConfirmAsync("粘贴可编辑表格",
                $"将 {source.Rows.Length} 行、{source.ColumnWidths.Length} 列的表格添加到当前幻灯片。", preview.Notices);
            if (choice is null) return;
            if (!ReferenceEquals(Session, session) || CurrentSlide?.Id != preview.SlideId || !CanEdit)
                throw new InvalidOperationException("目标幻灯片已更改。请选择位置后重试。");
            var edit = preview.Prepare(choice.Value, acceptChanges: true, position: position);
            var previous = (_picked, _selection);
            _picked = preview.ObjectId;
            _selection = ImmutableHashSet.Create(preview.ObjectId);
            try { session.Execute(EditCommand.Create(preview.Snapshot, edit, "Desktop")); }
            catch
            {
                (_picked, _selection) = previous;
                throw;
            }
            SetStatus("已粘贴可编辑表格。");
        }
        finally { _reviewingClipboard = false; }
    }

    private async Task PasteRichClipboardAsync(WorksRichClipboard source, (double X, double Y)? position)
    {
        if (!CanPasteObjects || !TryCommitInput() || Session is not { } session || CurrentSlide is not { } slide) return;
        _reviewingClipboard = true;
        try
        {
            var preview = PowerPointSdk.PreviewPasteRich(session.Snapshot, slide.Id, source);
            var choice = await WorksClipboardHost.ConfirmAsync("粘贴到幻灯片", WorksClipboardHost.RichSummary(source), preview.Notices);
            if (choice is null) return;
            if (!ReferenceEquals(Session, session) || CurrentSlide?.Id != preview.SlideId || !CanEdit)
                throw new InvalidOperationException("目标幻灯片已更改。请选择位置后重试。");
            var edit = preview.Prepare(choice.Value, acceptChanges: true, out var ids, position);
            var previous = (_picked, _selection);
            _picked = ids[0];
            _selection = ids.ToImmutableHashSet();
            try { session.Execute(EditCommand.Create(preview.Snapshot, edit, "Desktop")); }
            catch
            {
                (_picked, _selection) = previous;
                throw;
            }
            SetStatus($"已粘贴 {ids.Length} 个幻灯片对象");
        }
        finally { _reviewingClipboard = false; }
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
