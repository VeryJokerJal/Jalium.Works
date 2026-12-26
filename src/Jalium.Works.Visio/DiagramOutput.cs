using System.Globalization;
using System.Text;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Visio;

public static partial class VisioSdk
{
    /// <summary>Exports one printable page at its drawing size. No images, external fonts or scripts are referenced.</summary>
    public static byte[] RenderSvg(DiagramDocument document, Guid pageId, CancellationToken token = default)
    {
        var scene = GetScene(document, pageId, DiagramTarget.Print, token);
        var page = scene.Page;
        using var bytes = new MemoryStream();
        using var xml = XmlWriter.Create(bytes, new XmlWriterSettings { Encoding = new UTF8Encoding(false), OmitXmlDeclaration = true });
        const string ns = "http://www.w3.org/2000/svg";
        Begin("svg");
        Set("width", Number(page.Width) + "pt");
        Set("height", Number(page.Height) + "pt");
        Set("viewBox", $"0 0 {Number(page.Width)} {Number(page.Height)}");
        Set("role", "img");
        Set("aria-labelledby", "page-title");
        Begin("title");
        Set("id", "page-title");
        xml.WriteString(page.Name);
        End();
        foreach (var item in DiagramArtwork.Build(scene, token))
        {
            Begin("g");
            Set("id", "item-" + item.Id.ToString("N"));
            if (item.Offset != default)
                Set("transform", $"translate({Number(item.Offset.X)} {Number(item.Offset.Y)})");
            if (item.Title.Length > 0) xml.WriteElementString("title", ns, item.Title);
            DrawPath(item.Outline, item.Fill, item.Stroke, item.IsLine ? 1.65 : 1.45);
            if (item.Detail.Length > 0) DrawPath(item.Detail, item.IsLine ? item.Stroke : null, item.IsLine ? null : item.Stroke, 1.45);
            foreach (var label in item.Labels)
            {
                var box = label.Box;
                if (item.IsLine)
                {
                    Begin("rect");
                    Set("x", Number(box.X));
                    Set("y", Number(box.Y));
                    Set("width", Number(box.Width));
                    Set("height", Number(box.Height));
                    Set("rx", "4");
                    Set("fill", "#FFFFFF");
                    End();
                }
                var lines = label.Text.Split('\n');
                double top = box.Center.Y - (lines.Length - 1) * label.Size * .675 + label.Size * .35;
                for (int i = 0; i < lines.Length; i++)
                {
                    Begin("text");
                    Set("x", Number(box.Center.X));
                    Set("y", Number(top + label.Size * 1.35 * i));
                    Set("text-anchor", "middle");
                    Set("font-family", "Segoe UI, Microsoft YaHei, Noto Sans CJK SC, sans-serif");
                    Set("font-size", Number(label.Size));
                    if (label.Bold) Set("font-weight", "bold");
                    Set("fill", label.Ink);
                    xml.WriteString(lines[i]);
                    End();
                }
            }
            End();
            if (bytes.Length > 32 * 1024 * 1024) throw new InvalidDataException("图示 SVG 输出超出容量。");
        }
        End();
        xml.Flush();
        return bytes.ToArray();

        static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        void Begin(string name) => xml.WriteStartElement(name, ns);
        void End() => xml.WriteEndElement();
        void Set(string name, string value) => xml.WriteAttributeString(name, value);
        void DrawPath(FixedPathSegment[] path, string? fill, string? stroke, double width)
        {
            Begin("path");
            Set("d", DiagramDrawing.Data(path));
            Set("fill", fill ?? "none");
            if (stroke is not null)
            {
                Set("stroke", stroke);
                Set("stroke-width", Number(width));
                Set("stroke-linejoin", "round");
                Set("stroke-linecap", "round");
            }
            End();
        }
    }

    /// <summary>Renders all pages as searchable vector PDF, fitting each page to its own printable paper box.</summary>
    public static Task<PdfArtifact> RenderPdfAsync(DiagramDocument document, FixedPageSettings? settings = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Task.Run(() =>
        {
            Validate(document, token);
            var pages = document.Pages.Select(page =>
                new VectorPage(page.Paper.Width, page.Paper.Height, (canvas, label) =>
                    DrawPage(GetScene(document, page.Id, DiagramTarget.Print, token), canvas, label, token)));
            return DocumentOutput.RenderVectorPdf(document.Id, document.Name, document.Revision, pages, settings, token);
        }, token);
    }

    public static Task ExportSvgAsync(DiagramDocument document, Guid pageId, string path, bool overwrite = false,
        CancellationToken token = default) =>
        AtomicFile.WriteAsync(Path.GetFullPath(path), RenderSvg(document, pageId, token), overwrite, token);

    public static async Task ExportPdfAsync(DiagramDocument document, string path, bool overwrite = false,
        FixedPageSettings? settings = null, CancellationToken token = default)
    {
        var result = await RenderPdfAsync(document, settings, token).ConfigureAwait(false);
        await AtomicFile.WriteAsync(Path.GetFullPath(path), result.Bytes, overwrite, token).ConfigureAwait(false);
    }

    private static void DrawPage(DiagramScene scene, FixedPageCanvas canvas, DrawPageLabel label, CancellationToken token)
    {
        var page = scene.Page;
        var paper = page.Paper;
        double scale = Math.Min((paper.Width - 2 * paper.Margin) / page.Width, (paper.Height - 2 * paper.Margin) / page.Height);
        canvas.Save();
        canvas.Translate((float)((paper.Width - page.Width * scale) / 2), (float)((paper.Height - page.Height * scale) / 2));
        canvas.Scale((float)scale);
        canvas.ClipRect(FixedPageRect.Create((float)page.Width, (float)page.Height));
        foreach (var item in DiagramArtwork.Build(scene, token))
        {
            canvas.Save();
            canvas.Translate((float)item.Offset.X, (float)item.Offset.Y);
            uint ink = Color(item.Stroke);
            var stroke = new SlideSvgStroke(ink, item.IsLine ? 1.65f : 1.45f, SlideSvgLineCap.Round, SlideSvgLineJoin.Round, 4);
            canvas.DrawPath(item.Outline, item.Fill is { } fill ? Color(fill) : null, stroke);
            if (item.Detail.Length > 0) canvas.DrawPath(item.Detail, item.IsLine ? ink : null, item.IsLine ? null : stroke);
            foreach (var caption in item.Labels)
            {
                var b = caption.Box;
                var box = FixedPageRect.Create((float)b.X, (float)b.Y, (float)b.Width, (float)b.Height);
                if (item.IsLine) canvas.DrawRoundRect(box, 4, 4, new(FixedPageColor.White));
                label(caption.Text, box, (float)caption.Size, Color(caption.Ink), caption.Bold);
            }
            canvas.Restore();
        }
        canvas.Restore();

        static uint Color(string value) => FixedPageColor.Parse(value, FixedPageColor.Black);
    }
}
