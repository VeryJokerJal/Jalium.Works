#if !WINDOWS
using Jalium.UI;
using Jalium.UI.Documents;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;

namespace Jalium.Works.Sdk.UI;

internal sealed class FixedPagePrintPaginator(int pageCount, Func<int, (Size Size, DecodedImage Image)> renderPage)
    : DocumentPaginator, IDocumentPaginatorSource, IDisposable
{
    private BitmapImage? _current;
    public override bool IsPageCountValid => true;
    public override int PageCount => pageCount;
    public override Size PageSize { get; set; }
    public override IDocumentPaginatorSource Source => this;
    public DocumentPaginator DocumentPaginator => this;

    public override DocumentPage GetPage(int pageNumber)
    {
        if ((uint)pageNumber >= (uint)PageCount) return DocumentPage.Missing;
        var (size, image) = renderPage(pageNumber);
        _current?.Dispose();
        _current = BitmapImage.FromDecodedImage(image);
        var drawing = new DrawingVisual();
        var bounds = new Rect(new Point(0, 0), size);
        using (var context = drawing.RenderOpen())
            context.DrawImage(_current, bounds);
        return new DocumentPage(drawing, size, bounds, bounds);
    }

    public void Dispose() => _current?.Dispose();
}
#endif
