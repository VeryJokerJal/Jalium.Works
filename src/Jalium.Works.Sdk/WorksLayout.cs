using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Sdk;

/// <summary>Queries immutable fixed-page layouts in PDF points with a top-left origin.</summary>
public static class WorksLayout
{
    internal static async Task<LayoutSnapshot> BuildAsync(DocumentSnapshot snapshot, LayoutOptions options,
        DocumentOutput.PresentationPageCache? pages, CancellationToken token, WorksheetPrintSource? worksheetSource = null)
    {
        if (options.MaxPages is < 1 or > 500)
            throw WorksSdk.Error("INVALID_ARGUMENT", "layout", "布局页预算必须介于 1 和 500。", "设置有效的布局页预算。");
        if (!options.IncludeTextGeometry && snapshot.Document is PdfDocument source)
        {
            var imported = await Task.Run(() =>
            {
                if (!NativePdfStructure.TryReadLayoutSizes(source.Bytes.AsMemory(), out var sizes, token)) return null;
                return BuildPageSizes(snapshot, new(snapshot.Revision, sizes.Length, source.Bytes.ToArray()),
                    options, sizes, token);
            }, token).ConfigureAwait(false);
            if (imported is not null) return imported;
        }
        var artifact = await DocumentOutput.RenderPdfAsync(snapshot, "Jalium Works Layout", null, pages, token, worksheetSource).ConfigureAwait(false);
        return await Task.Run(() => Inspect(snapshot, artifact, options, token), token).ConfigureAwait(false);
    }

    private static LayoutSnapshot Inspect(DocumentSnapshot snapshot, PdfArtifact artifact, LayoutOptions options, CancellationToken token)
    {
        if (artifact.GraphicsPageSize is { } graphicsSize)
            return Build(snapshot, artifact, options, artifact.PageCount, _ => new(graphicsSize.Width, graphicsSize.Height), token);
        if (!options.IncludeTextGeometry && artifact.WordGeometry is { } authoredWord)
            return Build(snapshot, artifact, options, artifact.PageCount, index => new(authoredWord[index].Width, authoredWord[index].Height), token);
        if (!options.IncludeTextGeometry && snapshot.Document is not PdfDocument &&
            NativePdfStructure.TryReadLayoutSizes(artifact.Bytes, out var sizes, token))
            return BuildPageSizes(snapshot, artifact, options, sizes, token);
        if (options.IncludeTextGeometry && NativeWordLayoutWords.TryRead(artifact, options.MaxPages, out var native, token))
            return Build(snapshot, artifact, options, native.Length, index => native[index], token);
        return InspectFallback(snapshot, artifact, options, token);
    }

    private static LayoutSnapshot BuildPageSizes(DocumentSnapshot snapshot, PdfArtifact artifact, LayoutOptions options,
        ImmutableArray<(double Width, double Height)> sizes, CancellationToken token) =>
        Build(snapshot, artifact, options, sizes.Length, index => new(sizes[index].Width, sizes[index].Height), token);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static LayoutSnapshot InspectFallback(DocumentSnapshot snapshot, PdfArtifact artifact, LayoutOptions options, CancellationToken token)
    {
        using var pdf = PdfFile.Open(artifact.Bytes, new UglyToad.PdfPig.ParsingOptions { UseActualText = true });
        return Build(snapshot, artifact, options, pdf.NumberOfPages, index =>
        {
            var page = pdf.GetPage(index + 1);
            return new(page.Width, page.Height, options.IncludeTextGeometry ? page.GetWords().Select(word =>
            {
                var bounds = word.BoundingBox;
                return new LayoutWord(word.Text, new(bounds.Left, page.Height - bounds.Top,
                    bounds.Right - bounds.Left, bounds.Top - bounds.Bottom));
            }) : null);
        }, token);
    }

    private static LayoutSnapshot Build(DocumentSnapshot snapshot, PdfArtifact artifact, LayoutOptions options, int pageCount,
        Func<int, LayoutPageGeometry> getPage, CancellationToken token)
    {
        if (pageCount > options.MaxPages)
            throw WorksSdk.Error("RESOURCE_LIMIT", "layout", "文档页数超出布局预算。", "增加页预算或拆分文档。");
        var pages = ImmutableArray.CreateBuilder<LayoutPage>(pageCount);
        var slides = (snapshot.Document as PresentationDocument)?.Slides.Where(slide => !slide.Hidden).ToArray();
        bool truncated = false;
        int geometryRemaining = 120_000;
        for (int i = 0; i < pageCount; i++)
        {
            token.ThrowIfCancellationRequested();
            var page = getPage(i);
            var paper = new LayoutRect(0, 0, page.Width, page.Height);
            var content = ImmutableArray.CreateBuilder<LayoutNode>();
            if (slides is not null && i < slides.Length)
            {
                var readingOrder = SlideReadingOrder.Resolve(slides[i]).SelectMany(shape => SlideObjectTree.Project(shape))
                    .Select((shape, index) => (shape.Id, index))
                    .ToDictionary(entry => entry.Id, entry => entry.index);
                int layer = 1;
                foreach (var shape in SlideObjectTree.Project(slides[i].Objects))
                {
                    var bounds = Rotate(shape.Bounds, shape.Rotation).Intersect(paper);
                    int paintLayer = layer++;
                    if (bounds.Width == 0 || bounds.Height == 0) continue;
                    var role = shape.Kind switch
                    {
                        SlideObjectKind.Image or SlideObjectKind.Media => LayoutRole.Image, SlideObjectKind.Table => LayoutRole.Table,
                        SlideObjectKind.Chart => LayoutRole.Chart, _ => LayoutRole.Shape
                    };
                    var label = SlideReadingOrder.GetName(shape);
                    content.Add(new LayoutNode(shape.Id, role, bounds, label, shape.Id, paintLayer)
                    {
                        ReadingIndex = readingOrder[shape.Id], OmitFromAccessibility = shape.IsDecorative
                    });
                    if (shape.Table is { } table)
                        foreach (var cell in table.Layout(shape.Bounds))
                        {
                            var rectangle = Rotate(cell.Bounds, shape.Rotation, shape.Bounds).Intersect(paper);
                            if (rectangle.Width > 0 && rectangle.Height > 0)
                            {
                                var id = Identity(shape.Id, 0, cell.Range.Top, cell.Range.Left);
                                var coordinate = new CellAddress(cell.Range.Top, cell.Range.Left);
                                content.Add(new LayoutNode(id, LayoutRole.TableCell, rectangle,
                                    cell.Cell.Text.Length == 0 ? coordinate.ToString() : $"{coordinate} {cell.Cell.Text}", shape.Id, paintLayer)
                                    { OmitFromAccessibility = shape.IsDecorative });
                            }
                        }
                }
            }
            if (page.Words is not null && geometryRemaining > 0)
            {
                int index = 0;
                foreach (var word in page.Words)
                {
                    if (geometryRemaining == 0)
                    {
                        truncated = true;
                        break;
                    }
                    if ((index & 255) == 0) token.ThrowIfCancellationRequested();
                    var rectangle = word.Bounds;
                    if (!rectangle.IsValid || rectangle.Width <= 0 || rectangle.Height <= 0)
                        continue;
                    content.Add(new LayoutNode(Identity(snapshot, i + 1, index++), LayoutRole.Text, rectangle, word.Text, Layer: 0)
                    { OmitFromAccessibility = slides is not null && i < slides.Length });
                    geometryRemaining--;
                }
            }
            else if (page.Words is not null) truncated = true;
            pages.Add(new LayoutPage(i + 1, paper, content.ToImmutable()));
        }
        var diagnostic = truncated ? ImmutableArray.Create(WorksSdk.Diagnostic("LAYOUT_TEXT_TRUNCATED", "layout",
            "文本几何已达到当前预算。PDF 页面仍可完整呈现。", "按较小文档生成语义几何。", severity: WorksSeverity.Warning)) : [];
        return new LayoutSnapshot(snapshot.Document.Id, snapshot.Revision, pages.MoveToImmutable(),
            System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(artifact.Bytes), diagnostic);
    }

    public static ViewportFrame RenderViewport(LayoutSnapshot layout, int pageNumber, LayoutRect viewport, double deviceUnitsPerPoint = 1.0)
    {
        var page = GetPage(layout, pageNumber);
        if (!viewport.IsValid || !double.IsFinite(deviceUnitsPerPoint) || deviceUnitsPerPoint is < .05 or > 32)
            throw WorksSdk.Error("INVALID_ARGUMENT", "viewport", "视口或比例无效。", "使用有效的点坐标和缩放比例。");
        var visible = viewport.Intersect(page.Bounds);
        if (visible.Width == 0 || visible.Height == 0)
            return new ViewportFrame(layout.DocumentId, layout.Revision, viewport, visible, null, []);
        return new ViewportFrame(layout.DocumentId, layout.Revision, viewport, visible,
            new PagePaintCommand(pageNumber, visible, deviceUnitsPerPoint, layout.FixedPagePdf),
            page.Content.Where(node => node.Bounds.Intersects(visible)).ToImmutableArray());
    }

    public static ImmutableArray<LayoutNode> HitTest(LayoutSnapshot layout, int pageNumber, LayoutPoint point, double tolerance = 2)
    {
        var page = GetPage(layout, pageNumber);
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(tolerance) || tolerance is < 0 or > 300)
            throw WorksSdk.Error("INVALID_ARGUMENT", "hit-test", "命中测试坐标或容差无效。", "核对布局点坐标。");
        var area = new LayoutRect(point.X - tolerance, point.Y - tolerance, tolerance * 2, tolerance * 2);
        return page.Content.Where(node => node.Bounds.Intersects(area))
            .OrderByDescending(node => node.Layer).ThenBy(node => node.Bounds.Width * node.Bounds.Height)
            .ThenBy(node => node.Role == LayoutRole.TableCell ? 0 : 1).ToImmutableArray();
    }

    public static AccessibilityNode GetAccessibilityTree(LayoutSnapshot layout, int pageNumber, LayoutRect viewport, Guid? focused = null)
    {
        var page = GetPage(layout, pageNumber);
        var frame = RenderViewport(layout, pageNumber, viewport);
        var visible = frame.VisibleNodes.Where(node => !node.OmitFromAccessibility).ToArray();
        var cells = visible.Where(node => node.Role == LayoutRole.TableCell).ToLookup(node => node.ObjectId);
        var children = visible.Where(node => node.Role != LayoutRole.TableCell).OrderBy(node => node.ReadingIndex ?? int.MaxValue)
            .Select(node => ToAccessible(node, node.Role == LayoutRole.Table
                ? cells[node.Id].Select(cell => ToAccessible(cell, [])).ToImmutableArray() : [])).ToImmutableArray();
        return new AccessibilityNode(Identity(layout.DocumentId, layout.Revision, pageNumber, -1), LayoutRole.Page,
            $"第 {pageNumber} 页", page.Bounds, false, children);

        AccessibilityNode ToAccessible(LayoutNode node, ImmutableArray<AccessibilityNode> descendants)
            => new(node.Id, node.Role, node.Label.Length > 0 ? node.Label : node.Role switch
            {
                LayoutRole.Image => "图片", LayoutRole.Shape => "形状", LayoutRole.Table => "表格", LayoutRole.Chart => "图表", _ => ""
            }, node.Bounds, node.Id == focused, descendants);
    }

    private static LayoutPage GetPage(LayoutSnapshot layout, int pageNumber)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return pageNumber > 0 && pageNumber <= layout.Pages.Length && layout.Pages[pageNumber - 1].PageNumber == pageNumber
            ? layout.Pages[pageNumber - 1]
            : throw WorksSdk.Error("OBJECT_NOT_FOUND", "layout", "页面在当前布局中不存在。", "仅查询布局范围内的页码。");
    }

    private static LayoutRect Rotate(LogicalBounds bounds, double degrees, LogicalBounds? origin = null)
    {
        origin ??= bounds;
        double angle = degrees * Math.PI / 180;
        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        double x = origin.X + origin.Width / 2, y = origin.Y + origin.Height / 2;
        double dx = bounds.X + bounds.Width / 2 - x, dy = bounds.Y + bounds.Height / 2 - y;
        double width = Math.Abs(bounds.Width * cos) + Math.Abs(bounds.Height * sin);
        double height = Math.Abs(bounds.Width * sin) + Math.Abs(bounds.Height * cos);
        return new LayoutRect(x + dx * cos - dy * sin - width / 2, y + dx * sin + dy * cos - height / 2, width, height);
    }

    private static Guid Identity(DocumentSnapshot snapshot, int page, int index) => Identity(snapshot.Document.Id, snapshot.Revision, page, index);
    private static Guid Identity(Guid documentId, long revision, int page, int index)
    {
        Span<byte> buffer = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{documentId:N}/{revision}/{page}/{index}")), buffer);
        return new Guid(buffer[..16]);
    }
}
