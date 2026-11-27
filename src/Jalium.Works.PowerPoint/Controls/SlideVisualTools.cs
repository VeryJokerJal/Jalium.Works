using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private async Task InsertModelAsync()
    {
        if (!TryCommitInput() || !CanEdit || _document is not { } deck || CurrentSlide is not { } slide || Window.GetWindow(this) is not { } owner)
            return;
        var model = new Microsoft.Win32.OpenFileDialog { Title = "插入三维模型", Filter = "二进制 glTF 模型|*.glb" };
        if (model.ShowDialog(owner) != true) return;
        var poster = new Microsoft.Win32.OpenFileDialog { Title = "选择三维模型的静态预览图", Filter = "PNG 或 JPEG 图片|*.png;*.jpeg;*.jpg" };
        if (poster.ShowDialog(owner) != true) return;
        try
        {
            var source = await SlideVisualAsset.OpenGlbAsync(model.FileName);
            var preview = await RasterAsset.OpenAsync(poster.FileName);
            InsertPreparedVisual(deck, slide, source, preview, Path.GetFileNameWithoutExtension(model.FileName));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Report?.Invoke(error.Message);
        }
    }

    private void InsertPreparedVisual(PresentationDocument deck, Slide slide, SlideVisualAsset asset, RasterAsset? poster, string title)
    {
        if (!ReferenceEquals(_document, deck) || CurrentSlide?.Id != slide.Id || !CanEdit)
        {
            Report?.Invoke("幻灯片在读取图形期间发生变化，请重新插入。");
            return;
        }
        var (shape, preview) = PowerPointSdk.CreateVisualShape(deck, asset, poster, null, title);
        Guid? previous = _picked;
        _picked = shape.Id;
        var edit = new SetSlides(deck.Slides.SetItem(_index, slide with { Objects = slide.Objects.Add(shape) }),
            preview is null ? [] : [preview], AddVisualAssets: [asset]);
        if (!Execute(edit)) _picked = previous;
    }
}
