using System.Globalization;
using System.Text;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfFile = PdfSharp.Pdf.PdfDocument;

namespace Jalium.Works.Pdf;

internal static class PdfAnnotationAppearance
{
    internal static void Apply(PdfFile file, PdfDictionary annotation, PdfAnnotationDraft draft,
        PdfAnnotationGeometry geometry, PdfRectangle rect, int maximumStrokePoints)
    {
        var elements = annotation.Elements;
        elements.SetName("/Subtype", draft.Kind == PdfAnnotationKind.Note ? "/Text" : "/" + draft.Kind);
        var box = draft.Bounds;
        var buffer = new StringBuilder("q\n");
        var resources = new PdfDictionary(file);
        XPoint Position(double x, double y) => geometry.ToPdf(new PdfAnnotationPoint(
            box.Left + (box.Right - box.Left) * x, box.Top + (box.Bottom - box.Top) * y));
        void Number(double value) => buffer.Append(value.ToString("0.#####", CultureInfo.InvariantCulture));
        void DrawPoint(XPoint point, string operation)
        {
            Number(point.X - rect.X1);
            buffer.Append(' ');
            Number(point.Y - rect.Y1);
            buffer.Append(' ').Append(operation).Append('\n');
        }
        void Line(double x1, double y1, double x2, double y2)
        {
            DrawPoint(Position(x1, y1), "m");
            DrawPoint(Position(x2, y2), "l");
            buffer.Append("S\n");
        }
        void Outline(double left, double top, double right, double bottom, string op)
        {
            DrawPoint(Position(left, top), "m");
            DrawPoint(Position(right, top), "l");
            DrawPoint(Position(right, bottom), "l");
            DrawPoint(Position(left, bottom), "l");
            buffer.Append("h ").Append(op).Append('\n');
        }
        void Color(double r, double g, double b)
        {
            elements.SetValue("/C", Numbers(file, r, g, b));
            var value = FormattableString.Invariant($"{r:0.###} {g:0.###} {b:0.###}");
            buffer.Append(value).Append(" rg\n").Append(value).Append(" RG\n");
        }

        if (draft.Kind != PdfAnnotationKind.Ink && !draft.Stroke.IsDefaultOrEmpty)
            throw new ArgumentException("只有手绘批注可以包含轨迹。", nameof(draft));
        switch (draft.Kind)
        {
            case PdfAnnotationKind.Highlight:
            case PdfAnnotationKind.Underline:
            {
                var a = Position(0, 0);
                var b = Position(1, 0);
                var c = Position(0, 1);
                var d = Position(1, 1);
                // Readers commonly interpret the pairs as top and bottom edges. The normal appearance
                // carries the authoritative rendering independent of that text-markup convention.
                elements.SetValue("/QuadPoints", Numbers(file, a.X, a.Y, b.X, b.Y, c.X, c.Y, d.X, d.Y));
                if (draft.Kind == PdfAnnotationKind.Highlight)
                {
                    Color(1, .76, .08);
                    var style = new PdfDictionary(file);
                    style.Elements.SetName("/Type", "/ExtGState");
                    style.Elements.SetName("/BM", "/Multiply");
                    style.Elements.SetReal("/ca", .38);
                    var states = new PdfDictionary(file);
                    states.Elements.SetValue("/Mark", style);
                    resources.Elements.SetValue("/ExtGState", states);
                    buffer.Append("/Mark gs\n");
                    Outline(0, 0, 1, 1, "f");
                }
                else
                {
                    Color(.09, .41, .65);
                    buffer.Append("1 w\n");
                    Line(0, .9, 1, .9);
                }
                break;
            }
            case PdfAnnotationKind.Note:
                Color(.96, .73, .18);
                elements.SetName("/Name", "/Comment");
                elements.SetBoolean("/Open", false);
                Outline(.08, .09, .92, .80, "f");
                DrawPoint(Position(.22, .75), "m");
                DrawPoint(Position(.22, .98), "l");
                DrawPoint(Position(.46, .75), "l");
                buffer.Append("h f\n0.258 0.212 0.111 RG\n1 w\n");
                Line(.26, .36, .74, .36);
                Line(.26, .55, .65, .55);
                break;
            case PdfAnnotationKind.Ink:
            {
                Color(.09, .41, .65);
                var stroke = draft.Stroke;
                if (stroke.IsDefault || stroke.Length < 2 || stroke.Length > maximumStrokePoints ||
                    stroke.Any(point => point.X < box.Left || point.X > box.Right || point.Y < box.Top || point.Y > box.Bottom))
                    throw new ArgumentException("手绘批注需要区域内至少两个采样点，且不得超过轨迹预算。", nameof(draft));
                var coordinates = new PdfArray(file);
                buffer.Append("1 J 1 j 1.75 w\n");
                for (int i = 0; i < stroke.Length; i++)
                {
                    var point = geometry.ToPdf(stroke[i]);
                    coordinates.Elements.Add(new PdfReal(point.X));
                    coordinates.Elements.Add(new PdfReal(point.Y));
                    DrawPoint(point, i == 0 ? "m" : "l");
                }
                var list = new PdfArray(file);
                list.Elements.Add(coordinates);
                elements.SetValue("/InkList", list);
                buffer.Append("S\n");
                break;
            }
            case PdfAnnotationKind.Stamp:
                Color(.08, .40, .33);
                elements.SetName("/Name", "/Approved");
                buffer.Append("1 J 1 j 1.6 w\n");
                Outline(.045, .12, .955, .88, "S");
                DrawPoint(Position(.23, .51), "m");
                DrawPoint(Position(.36, .67), "l");
                DrawPoint(Position(.73, .33), "l");
                buffer.Append("S\n");
                break;
        }
        buffer.Append("Q\n");
        var form = new PdfDictionary(file);
        form.Elements.SetName("/Type", "/XObject");
        form.Elements.SetName("/Subtype", "/Form");
        form.Elements.SetRectangle("/BBox", new PdfRectangle(new XPoint(0, 0), new XPoint(rect.Width, rect.Height)));
        form.Elements.SetValue("/Resources", resources);
        form.CreateStream(Encoding.ASCII.GetBytes(buffer.ToString()));
        file.Internals.AddObject(form);
        var appearances = new PdfDictionary(file);
        appearances.Elements.SetValue("/N", form.Reference!);
        elements.SetValue("/AP", appearances);
    }

    private static PdfArray Numbers(PdfFile file, params double[] values)
    {
        var array = new PdfArray(file);
        foreach (double value in values) array.Elements.Add(new PdfReal(value));
        return array;
    }
}
