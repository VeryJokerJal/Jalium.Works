using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        internal WorksheetPrintSource? WorksheetSource { get; set; }
        private DateTimeOffset WorksheetInstant { get; set; }
        private int WorksheetPageTotal { get; set; }

        private void DrawWorksheetPageBands(WorksheetPageDrawing drawing, string sheetName, WorksheetPrintSettings settings, int sheetPage, double scale)
        {
            if (settings.PageBands is not { } bands) return;
            var (pageWidth, pageHeight) = settings.PaperPoints();
            var margins = settings.Margins;
            int number = settings.FirstPageNumber is { } first ? first + sheetPage - 1 : _pageCount;
            var fields = new WorksheetPageFields(number, WorksheetPageTotal, sheetName, WorksheetSource?.FileName ?? "",
                WorksheetSource?.Directory ?? "", WorksheetInstant, culture ?? CultureInfo.CurrentCulture);
            float left = (float)((bands.AlignWithMargins ? margins.Left : .3) * 72);
            float right = (float)(pageWidth - (bands.AlignWithMargins ? margins.Right : .3) * 72);
            float width = (right - left) / 3;
            float factor = bands.ScaleWithDocument ? (float)scale : 1;
            float bodyTop = (float)(margins.Top * 72), bodyBottom = (float)(pageHeight - margins.Bottom * 72);
            float headerTop = Math.Clamp((float)(margins.Header * 72), 0, Math.Max(0, bodyTop - 12));
            float footerBottom = Math.Clamp((float)(pageHeight - margins.Footer * 72), Math.Min((float)pageHeight, bodyBottom + 12), (float)pageHeight);
            DrawBand(bands.ForPage(true, sheetPage, number), headerTop, bodyTop, bottomAligned: false);
            DrawBand(bands.ForPage(false, sheetPage, number), bodyBottom, footerBottom, bottomAligned: true);

            void DrawBand(WorksheetPageBand? band, float top, float bottom, bool bottomAligned)
            {
                if (band is null || width <= 1 || bottom - top < 1) return;
                DrawSection(band.Left, band.LeftImage, left, ParagraphAlignment.Left);
                DrawSection(band.Center, band.CenterImage, left + width, ParagraphAlignment.Center);
                DrawSection(band.Right, band.RightImage, left + width * 2, ParagraphAlignment.Right);

                void DrawSection(string source, WorksheetPageBandImage? art, float x, ParagraphAlignment alignment)
                {
                    if (source.Length == 0) return;
                    float height = bottom - top;
                    float defaultPoints = 10 * factor;
                    const uint ink = 0xff272f2a;
                    var pieces = WorksheetPageBandCodes.Resolve(source, fields).Select(run =>
                    {
                        drawing.ReserveText(run.Text);
                        if (run.Picture && art is { } image)
                        {
                            var model = new TextPicture(image.Asset.Id, image.Asset.Id, image.Width * factor, image.Height * factor, image.Crop);
                            return new TextPiece("", null, defaultPoints, ink, Picture: new InlinePicture(model, image.Asset));
                        }
                        var format = run.Format;
                        return new TextPiece(run.Text, format.Font, (float)(format.PointSize ?? 10) * factor,
                            settings.Monochrome ? FixedPageColor.Black : FixedPageColor.Parse(format.Color, ink), format.Bold, format.Italic, format.Underline);
                    });
                    var lines = Lines(pieces, width, defaultPoints, height).ToArray();
                    float y = bottomAligned ? Math.Max(top, bottom - lines.Sum(line => line.Height)) : top;
                    var clip = FixedPageRect.Create(x, top, width, height);
                    foreach (var line in lines)
                    {
                        if (y >= bottom) break;
                        drawing.DrawLine(line, x, y, width, alignment, clip);
                        y += line.Height;
                    }
                }
            }
        }
    }
}
