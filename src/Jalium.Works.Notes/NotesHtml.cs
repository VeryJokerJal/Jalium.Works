using System.Globalization;
using System.Net;
using System.Text;
using Jalium.Works.Output;

namespace Jalium.Works.Notes;

public static partial class NotesSdk
{
    private static byte[] WritePageHtml(NotesSnapshot page, Guid id, CancellationToken token)
    {
        string title = RequirePage(page, id).Title;
        var media = new NotesImageCache(page);
        var images = new Dictionary<Guid, string>();
        var document = new StringBuilder();
        document.Append("""
            <!doctype html>
            <html lang="zh-CN"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'; base-uri 'none'">
            <style>
            body{background:#f6f8f7;color:#172922;margin:0;font:16px/1.65 system-ui,sans-serif}
            main{max-width:740px;padding:28px 20px;margin:auto;overflow-wrap:anywhere}
            article{margin:18px 0;background:white;border:1px solid #dce6e0;border-radius:12px;padding:18px 24px}
            h1{border-left:5px solid #226349;padding-left:14px;line-height:1.2;font-size:1.7rem}
            h2{font-size:1.25rem}p,pre,h2{white-space:pre-wrap;margin:.45em 0}
            pre{background:#eef3ef;padding:12px;border-radius:6px}
            table{width:100%;border-collapse:collapse}td,th{white-space:pre-wrap;padding:8px;border:1px solid #dce6e0;text-align:left}
            th{background:#eaf2ed}figure{margin:0}img,svg{max-width:100%;height:auto}
            figcaption,small{color:#50635a}a{color:#226349}
            </style>
            """);
        document.Append("<title>").Append(E(title)).Append("</title></head><body><main><h1>").Append(E(title)).AppendLine("</h1>");
        foreach (var item in page.Objects.OrderBy(o => o.Bounds.Y).ThenBy(o => o.Bounds.X))
        {
            token.ThrowIfCancellationRequested();
            document.Append("<article id=\"card-").Append(item.Id.ToString("N")).AppendLine("\">");
            switch (item.Content)
            {
                case NotesText text: WriteText(text); break;
                case NotesTable table:
                    document.AppendLine("<table>");
                    for (int r = 0; r < table.Rows.Length; r++)
                    {
                        string cell = r == 0 ? "th" : "td";
                        document.Append("<tr>");
                        foreach (string value in table.Rows[r])
                            document.Append('<').Append(cell).Append('>').Append(E(value)).Append("</").Append(cell).Append('>');
                        document.AppendLine("</tr>");
                    }
                    document.AppendLine("</table>");
                    break;
                case NotesInk ink: WriteHandwriting(item.Bounds, ink); break;
                case NotesImage image: Picture(image.AssetId, image.Caption); break;
                case NotesAttachment file:
                    if (file.PreviewAssetId is { } preview) Picture(preview, file.Caption);
                    else document.Append("<p>").Append(E(file.Caption)).AppendLine("</p>");
                    document.Append("<small>附件 · ").Append(E(media.FileName(file.AssetId))).AppendLine("</small>");
                    break;
            }
            document.AppendLine("</article>");
            CheckBudget();
        }
        document.AppendLine("</main></body></html>");
        var html = document.ToString();
        if (Encoding.UTF8.GetByteCount(html) > NotesValidation.MaximumStoreBytes) throw TooLarge();
        return Encoding.UTF8.GetBytes(html);

        void WriteText(NotesText text)
        {
            int index = 0;
            foreach (var block in text.Blocks)
            {
                if (block.Kind != NotesBlockKind.Numbered) index = 0;
                string tag = block.Kind switch { NotesBlockKind.Heading => "h2", NotesBlockKind.Code => "pre", _ => "p" };
                document.Append('<').Append(tag).Append('>');
                document.Append(block.Kind switch
                {
                    NotesBlockKind.Bullet => "• ", NotesBlockKind.Numbered => $"{++index}. ",
                    NotesBlockKind.Task => block.Checked ? "[x] " : "[ ] ", _ => ""
                });
                if (block.Target?.ObjectId is { } objectId)
                    document.Append("<a href=\"#card-").Append(objectId.ToString("N")).Append("\">").Append(E(block.Text)).Append("</a>");
                else document.Append(E(block.Text));
                if (block.Url is { } url) document.Append(" (").Append(E(url)).Append(')');
                document.Append("</").Append(tag).AppendLine(">");
                CheckBudget();
            }
        }

        void Picture(Guid key, string caption)
        {
            // Re-encode the visible pixels. Presentation-only access never embeds original file metadata.
            if (!images.TryGetValue(key, out var data))
            {
                var raster = media.Decode(key);
                var pixels = PngPageWriter.EncodeRgba(raster.Width, raster.Height, raster.Pixels);
                if (pixels.Length > NotesValidation.MaximumStoreBytes * 3 / 4) throw TooLarge();
                data = images[key] = Convert.ToBase64String(pixels);
            }
            if (document.Length + data.Length > NotesValidation.MaximumStoreBytes) throw TooLarge();
            document.Append("<figure><img src=\"data:image/png;base64,").Append(data).Append("\" alt=\"").Append(E(caption))
                .Append("\"><figcaption>").Append(E(caption)).AppendLine("</figcaption></figure>");
        }

        void WriteHandwriting(NotesBounds bounds, NotesInk ink)
        {
            document.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" role=\"img\" aria-label=\"手写笔迹\" viewBox=\"0 0 ")
                .Append(F(bounds.Width)).Append(' ').Append(F(bounds.Height)).AppendLine("\">");
            foreach (var stroke in ink.Strokes)
            {
                token.ThrowIfCancellationRequested();
                document.Append("<polyline fill=\"none\" stroke=\"").Append(stroke.Color).Append("\" stroke-width=\"")
                    .Append(F(stroke.Width)).Append("\" stroke-linecap=\"round\" stroke-linejoin=\"round\" points=\"");
                foreach (var point in stroke.Points) document.Append(F(point.X)).Append(',').Append(F(point.Y)).Append(' ');
                if (stroke.Points.Length == 1)
                    document.Append(F(stroke.Points[0].X)).Append(',').Append(F(stroke.Points[0].Y));
                document.AppendLine("\"/>");
            }
            document.AppendLine("</svg>");
        }

        void CheckBudget() { if (document.Length > NotesValidation.MaximumStoreBytes) throw TooLarge(); }
        static InvalidDataException TooLarge() => new("HTML 超出 64 MiB，请改用页面包或拆分图片。");
        static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        static string E(string value) => WebUtility.HtmlEncode(value);
    }
}
