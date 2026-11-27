using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;

internal static class SlideEquationExample
{
    internal const string Verified = "Reopened native PowerPoint OMML and verified inline equation baseline in fixed-page output.";

    internal static async Task VerifyAsync(CancellationToken token)
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(25, 25, 300, 100), "MODEL  VERIFIED", 24, "#215593");
        var slide = DocumentFactory.CreateSlide() with { Objects = [shape] };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 430, 270));
        var fraction = LinearMath.Parse(@"\frac{x_i^2}{\sqrt{y+1}}");
        PowerPointSdk.SetInlineEquation(session, slide.Id, shape.Id, 0, 6, 0, fraction);
        var rich = PowerPointSdk.GetRichText(session, slide.Id, shape.Id);
        PowerPointSdk.SetRichText(session, slide.Id, shape.Id, new([rich.Paragraphs[0].Format(6, 1, style => style with { Color = "#B1211A" })]));
        foreach (var format in new[] { DocumentFormat.Pptx, DocumentFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            if (format == DocumentFormat.Pptx)
            {
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var part = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
                XNamespace math = "http://schemas.openxmlformats.org/officeDocument/2006/math";
                XNamespace drawing2010 = "http://schemas.microsoft.com/office/drawing/2010/main";
                if (!XDocument.Load(part).Descendants(drawing2010 + "m").Any(body => body.Descendants(math + "f").Any()))
                    throw new InvalidDataException("The PPTX slide does not contain native DrawingML equation markup.");
            }
            stream.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions("math" + DocumentStore.Extension(format)), token);
            var equation = PowerPointSdk.GetEquations(reopened, slide.Id, shape.Id).Single();
            if (!reopened.Compatibility.IsEmpty || equation.Offset != 6 || equation.Expression is not MathFraction ||
                LinearMath.Format(equation.Expression) != LinearMath.Format(fraction))
                throw new InvalidDataException("The inline formula changed on reopen.");
            var layout = await reopened.LayoutAsync(cancellationToken: token);
            if ((await DocumentOutput.FindPdfAsync(layout.FixedPagePdf, "VERIFIED", token)).IsEmpty)
                throw new InvalidDataException("The fixed-page output omitted text following the inline formula.");
            using var png = new MemoryStream();
            await reopened.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72), cancellationToken: token);
            using var bitmap = SKBitmap.Decode(png.ToArray());
            int redTop = bitmap.Height, blueTop = bitmap.Height, redBottom = -1, blueBottom = -1, rule = 0;
            for (int y = 0; y < bitmap.Height; y++)
            {
                int redOnRow = 0;
                for (int x = 0; x < bitmap.Width; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.Red >= pixel.Blue + 70 && pixel.Red >= pixel.Green + 70)
                    {
                        redTop = Math.Min(redTop, y);
                        redBottom = y;
                        redOnRow++;
                    }
                    if (pixel.Blue >= pixel.Red + 55)
                    {
                        blueTop = Math.Min(blueTop, y);
                        blueBottom = y;
                    }
                }
                rule = Math.Max(rule, redOnRow);
            }
            if (blueBottom < 0 || redTop >= blueTop || redBottom <= blueBottom || rule < 20)
                throw new InvalidDataException("The inline fraction bar and its two levels did not surround the text baseline.");
        }
        Console.WriteLine(Verified);
    }
}
