using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Notes;

public static partial class NotesSdk
{
    private const uint PrintInk = 0xff172922, PrintEdge = 0xffdce6e0, PrintMute = 0xff50635a, PrintAccent = 0xff226349;

    private static VectorPage PrintPage(NotesSnapshot page, string title, CancellationToken token)
    {
        const float inset = 30, header = 84;
        var items = page.Objects.Where(o => o.Content is not NotesInk { Strokes.IsEmpty: true }).ToArray();
        double left = items.Select(o => o.Bounds.X).DefaultIfEmpty().Min();
        double top = items.Select(o => o.Bounds.Y).DefaultIfEmpty().Min();
        double width = Math.Max(740, 2 * inset + items.Select(o => o.Bounds.X + o.Bounds.Width - left).DefaultIfEmpty().Max());
        double height = Math.Max(420, header + inset + items.Select(o => o.Bounds.Y + o.Bounds.Height - top).DefaultIfEmpty().Max());
        double scale = .75 * Math.Min(1, 4096 / Math.Max(width, height));
        var media = new NotesImageCache(page);
        return new(width * scale, height * scale, (canvas, label) =>
        {
            canvas.Save();
            canvas.Scale((float)scale);
            canvas.DrawRect(FixedPageRect.Create((float)width, (float)height), new(0xfff7f9f8));
            canvas.DrawRect(FixedPageRect.Create((float)width, 62), new(FixedPageColor.White));
            canvas.DrawLine(0, 62, (float)width, 62, new(PrintEdge, 1));
            canvas.DrawRoundRect(FixedPageRect.Create(inset, 20, 4, 23), 2, 2, new(PrintAccent));
            label(title, FixedPageRect.Create(inset + 15, 17, (float)width - 2 * inset - 15, 29), 21, PrintInk, true, false);
            foreach (var item in items.Where(o => o.Content is not NotesInk).Concat(items.Where(o => o.Content is NotesInk)))
            {
                token.ThrowIfCancellationRequested();
                var bounds = item.Bounds;
                canvas.Save();
                canvas.Translate((float)(bounds.X - left) + inset, (float)(bounds.Y - top) + header);
                float w = (float)bounds.Width, h = (float)bounds.Height;
                canvas.ClipRect(FixedPageRect.Create(w, h));
                if (item.Content is NotesInk ink) PrintStrokes(canvas, ink, token);
                else PrintCard(item, w, h, media, canvas, label, token);
                canvas.Restore();
            }
            canvas.Restore();
        });
    }

    private static void PrintCard(NotesObject item, float w, float h, NotesImageCache media, FixedPageCanvas canvas,
        DrawPageLabel label, CancellationToken token)
    {
        var frame = FixedPageRect.Create(.5f, .5f, w - 1, h - 1);
        canvas.DrawRoundRect(frame, 8, 8, new(FixedPageColor.White));
        canvas.DrawRoundRect(frame, 8, 8, new(PrintEdge, 1));
        if (w <= 4 || h <= 4) return;
        float pad = Math.Min(12, Math.Min(w, h) / 10);
        var body = FixedPageRect.Create(pad, pad, w - 2 * pad, h - 2 * pad);
        switch (item.Content)
        {
            case NotesText text:
                int number = 0;
                float y = body.Top;
                foreach (var block in text.Blocks)
                {
                    token.ThrowIfCancellationRequested();
                    if (y >= body.Bottom) break;
                    if (block.Kind != NotesBlockKind.Numbered) number = 0;
                    string prefix = block.Kind switch
                    {
                        NotesBlockKind.Numbered => $"{++number}. ", NotesBlockKind.Bullet => "•  ",
                        NotesBlockKind.Task => block.Checked ? "[x]  " : "[ ]  ", _ => ""
                    };
                    bool heading = block.Kind == NotesBlockKind.Heading;
                    float size = heading ? 18 : 14;
                    var lines = (prefix + block.Text).ReplaceLineEndings("\n").Split('\n');
                    foreach (var line in lines)
                    {
                        if (y >= body.Bottom) break;
                        var space = new FixedPageRect(pad, y, body.Right, body.Bottom);
                        float used = label(line, space, size, block.Checked ? PrintMute : PrintInk, heading, false);
                        y += Math.Max(size * 1.3f, used);
                    }
                    y += heading ? 7 : 3;
                }
                break;
            case NotesTable table:
                float rowHeight = body.Height / table.Rows.Length;
                float cellWidth = body.Width / table.Rows[0].Length;
                for (int row = 0; row < table.Rows.Length; row++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int col = 0; col < table.Rows[row].Length; col++)
                    {
                        var cell = FixedPageRect.Create(pad + col * cellWidth, pad + row * rowHeight, cellWidth, rowHeight);
                        if (row == 0) canvas.DrawRect(cell, new(0xffeaf2ed));
                        canvas.DrawRect(cell, new(PrintEdge, .8f));
                        label(table.Rows[row][col], new(cell.Left + 3, cell.Top + 1, cell.Right - 3, cell.Bottom - 1),
                            13, row == 0 ? PrintAccent : PrintInk, row == 0);
                    }
                }
                break;
            case NotesImage image: Picture(image.AssetId, image.Caption); break;
            case NotesAttachment asset:
                string caption = string.IsNullOrWhiteSpace(asset.Caption) ? media.FileName(asset.AssetId) : asset.Caption;
                if (asset.PreviewAssetId is { } id) Picture(id, caption);
                else
                {
                    label("附件", FixedPageRect.Create(pad, pad, body.Width, 19), 12, PrintAccent, true, false);
                    label(caption, new(pad, pad + 24, body.Right, body.Bottom), 14, PrintInk, false, false);
                }
                break;
        }

        void Picture(Guid id, string caption)
        {
            var picture = media.Decode(id);
            float footer = caption.Length > 0 && body.Height > 45 ? 25 : 0;
            float scale = Math.Min(body.Width / picture.Width, (body.Height - footer) / picture.Height);
            float width = scale * picture.Width, height = scale * picture.Height;
            canvas.DrawImage(picture, FixedPageRect.Create((w - width) / 2, (h - footer - height) / 2, width, height), 255);
            if (footer > 0) label(caption, new(pad, body.Bottom - 18, body.Right, body.Bottom), 12, PrintMute, false, false);
        }
    }

    private static void PrintStrokes(FixedPageCanvas canvas, NotesInk ink, CancellationToken token)
    {
        foreach (var stroke in ink.Strokes)
        {
            token.ThrowIfCancellationRequested();
            uint color = FixedPageColor.Parse(stroke.Color, PrintInk);
            var last = stroke.Points[0];
            float size = Weight(last);
            canvas.DrawOval((float)last.X, (float)last.Y, size / 2, size / 2, new(color));
            foreach (var point in stroke.Points.AsSpan()[1..])
            {
                float next = Weight(point);
                canvas.DrawLine((float)last.X, (float)last.Y, (float)point.X, (float)point.Y,
                    new(color, (size + next) / 2, SlideSvgLineCap.Round, SlideSvgLineJoin.Round));
                size = next;
                last = point;
            }

            float Weight(NotesInkPoint p) => (float)(stroke.Width * (.35 + .95 * p.Pressure));
        }
    }

    private sealed class NotesImageCache(NotesSnapshot source)
    {
        private readonly Dictionary<Guid, NotesAsset> _assets = source.Assets.ToDictionary(a => a.Id);
        private readonly Dictionary<Guid, DecodedRaster> _decoded = [];
        private long _pixels;

        public string FileName(Guid id) => _assets[id].FileName;

        public DecodedRaster Decode(Guid id)
        {
            if (_decoded.TryGetValue(id, out var existing)) return existing;
            var image = RasterAsset.Read(_assets[id].Bytes.AsSpan());
            if ((_pixels += (long)image.PixelWidth * image.PixelHeight) > 32_000_000)
                throw new InvalidDataException("此页解码图片超过 3200 万像素，请拆分页面或导出原附件包。");
            return _decoded[id] = RasterAssetDecoder.Decode(image);
        }
    }
}
