using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;
using PdfFile = PdfSharp.Pdf.PdfDocument;
using static Jalium.Works.Pdf.PdfFormFile;

namespace Jalium.Works.Pdf;

internal static class PdfFormAppearance
{
    private const int MaximumPath = 2 * 1024 * 1024;
    internal const int MaximumTotalBytes = 32 * 1024 * 1024;

    internal static bool Supports(PdfDictionary widget) =>
        PdfAnnotationFile.ReadBox(widget) is { Width: >= 1 and <= 4000, Height: >= 1 and <= 4000 } &&
        Integer(Dict(widget.Elements["/MK"])?.Elements["/R"]) is null or 0;

    internal static void WriteText(PdfFile file, PdfDictionary widget, string? appearance, int alignment, string text,
        bool multiline, CancellationToken token, ref int remainingBytes)
    {
        using var drawing = new Drawing(widget, appearance, token);
        drawing.DrawText(text, alignment, multiline);
        drawing.Save(file, widget, ref remainingBytes);
    }

    internal static void WriteChoice(PdfFile file, PdfDictionary widget, string? appearance, int alignment,
        ImmutableArray<PdfFormChoice> options, ImmutableArray<string> values, bool combo, CancellationToken token, ref int remainingBytes)
    {
        using var drawing = new Drawing(widget, appearance, token);
        if (combo)
        {
            var value = values.IsEmpty ? "" : values[0];
            drawing.DrawText(options.FirstOrDefault(item => item.Value == value)?.Label ?? value, alignment, false);
        }
        else drawing.DrawOptions(options, values);
        drawing.Save(file, widget, ref remainingBytes);
    }

    private sealed class Drawing : IDisposable
    {
        private readonly CancellationToken _token;
        private readonly StringBuilder _stream = new("q\n");
        private readonly SKTypeface _primary = SKTypeface.Default;
        private readonly Dictionary<int, SKTypeface> _fallback = [];
        private readonly Dictionary<(SKTypeface, float), SKFont> _fonts = [];
        private readonly double _width, _height, _padding, _configuredPoints;
        private readonly string _foreground;

        internal Drawing(PdfDictionary widget, string? defaults, CancellationToken token)
        {
            _token = token;
            if (!Supports(widget)) throw new NotSupportedException("无法生成此 PDF 表单控件的外观。");
            var box = PdfAnnotationFile.ReadBox(widget)!;
            _width = box.Width;
            _height = box.Height;
            (_foreground, _configuredPoints) = ParseDefaults(defaults);
            var style = Dict(widget.Elements["/MK"]);
            var background = Color(style?.Elements["/BG"], stroke: false);
            var border = Color(style?.Elements["/BC"], stroke: true);
            var borderOptions = Dict(widget.Elements["/BS"]);
            var simpleBorder = PdfEditableFile.Direct(widget.Elements["/Border"]) as PdfArray;
            double lineWidth = Number(borderOptions?.Elements["/W"]) ??
                (simpleBorder is { Elements.Count: >= 3 } ? Number(simpleBorder.Elements[2]) : null) ?? 1;
            lineWidth = Math.Clamp(lineWidth, 0, Math.Min(_width, _height) * .25);
            _padding = Math.Min(2 + (border is null ? 0 : lineWidth), Math.Min(_width, _height) * .22);
            if (background is not null)
            {
                _stream.Append(background);
                Rectangle(0, 0, _width, _height, "f");
            }
            if (border is not null && lineWidth > 0)
            {
                _stream.Append(border);
                Write(lineWidth);
                _stream.Append("w\n");
                Rectangle(lineWidth / 2, lineWidth / 2, _width - lineWidth, _height - lineWidth, "S");
            }
            _stream.Append("/Tx BMC\nq\n");
            Rectangle(_padding, _padding, _width - 2 * _padding, _height - 2 * _padding, "W n");
        }

        internal void DrawText(string text, int alignment, bool multiline)
        {
            if (text.Length == 0) return;
            var lines = multiline ? text.ReplaceLineEndings("\n").Replace('\t', ' ').Split('\n') : [text];
            float points = InitialSize(multiline);
            if (!multiline && _configuredPoints <= 0)
            {
                float measured = Glyphs(lines[0], points).Sum(glyph => glyph.Width);
                if (measured > _width - 2 * _padding)
                    points = (float)Math.Max(1, points * (_width - 2 * _padding) / measured);
            }
            _stream.Append(_foreground);
            double leading = points * 1.28;
            double baseline = multiline ? _height - _padding - points : (_height - points) / 2 + points * .25;
            foreach (var line in lines)
            {
                _token.ThrowIfCancellationRequested();
                if (baseline < _padding - points * .22) break;
                if (!multiline)
                {
                    DrawLine(Glyphs(line, points), baseline, alignment);
                    break;
                }
                var take = new List<Glyph>();
                double advance = 0;
                foreach (var glyph in Glyphs(line, points))
                {
                    if (take.Count > 0 && advance + glyph.Width > _width - 2 * _padding)
                    {
                        DrawLine(take, baseline, alignment);
                        baseline -= leading;
                        if (baseline < _padding - points * .22) return;
                        take.Clear();
                        advance = 0;
                    }
                    take.Add(glyph);
                    advance += glyph.Width;
                }
                DrawLine(take, baseline, alignment);
                baseline -= leading;
            }
        }

        internal void DrawOptions(ImmutableArray<PdfFormChoice> options, ImmutableArray<string> values)
        {
            float points = InitialSize(true);
            double leading = points * 1.35;
            double baseline = _height - _padding - points;
            // The first requested option stays in view even when the native list is initially scrolled elsewhere.
            int start = 0;
            if (!values.IsEmpty)
            {
                while (start < options.Length && !values.Contains(options[start].Value)) start++;
                if (start == options.Length) start = 0;
            }
            for (int i = start; i < options.Length && baseline >= _padding - points * .22; i++, baseline -= leading)
            {
                var option = options[i];
                if (values.Contains(option.Value))
                {
                    _stream.Append("0.16 0.35 0.58 rg\n");
                    Rectangle(_padding, baseline - .28 * points, _width - 2 * _padding, leading, "f");
                    _stream.Append("1 g\n");
                }
                else _stream.Append(_foreground);
                DrawLine(Glyphs(option.Label, points), baseline, 0);
            }
        }

        private float InitialSize(bool multiline) => (float)Math.Clamp(_configuredPoints > 0
            ? _configuredPoints : Math.Min(12, (_height - 2 * _padding) * (multiline ? .7 : .82)), 1, 120);

        private List<Glyph> Glyphs(string text, float points)
        {
            var result = new List<Glyph>(text.Length);
            foreach (var scalar in text.EnumerateRunes())
            {
                _token.ThrowIfCancellationRequested();
                var category = Rune.GetUnicodeCategory(scalar);
                if (scalar.Value is >= 0x0590 and <= 0x109f or >= 0x1780 and <= 0x18af or >= 0xFB1D and <= 0xFEFF ||
                    category is UnicodeCategory.Format or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark ||
                    scalar == Rune.ReplacementChar)
                    throw new NotSupportedException("此表单值需要当前外观生成器无法可靠排版的文字。");
                SKFont font = Font(_primary, points);
                ushort id = font.GetGlyph(scalar.Value);
                if (id == 0 && !Rune.IsWhiteSpace(scalar))
                {
                    if (!_fallback.TryGetValue(scalar.Value, out var face))
                    {
                        face = SKFontManager.Default.MatchCharacter(scalar.Value)
                            ?? throw new NotSupportedException("系统字体缺少表单文字的字形。");
                        _fallback.Add(scalar.Value, face);
                    }
                    font = Font(face, points);
                    id = font.GetGlyph(scalar.Value);
                    if (id == 0) throw new NotSupportedException("系统字体缺少表单文字的字形。");
                }
                float width = font.MeasureText(scalar.ToString());
                if (!float.IsFinite(width) || width < 0) throw new InvalidDataException("表单字形字距无效。");
                result.Add(new(font, id, width, Rune.IsWhiteSpace(scalar)));
            }
            return result;
        }

        private SKFont Font(SKTypeface face, float points)
        {
            if (!_fonts.TryGetValue((face, points), out var font))
                _fonts.Add((face, points), font = new SKFont(face, points));
            return font;
        }

        private void DrawLine(List<Glyph> line, double baseline, int alignment)
        {
            double extent = line.Sum(glyph => glyph.Width);
            double x = alignment switch
            {
                1 => Math.Max(_padding, (_width - extent) / 2),
                2 => Math.Max(_padding, _width - _padding - extent),
                _ => _padding
            };
            foreach (var glyph in line)
            {
                if (x >= _width - _padding) break;
                if (!glyph.IsSpace)
                {
                    using var path = glyph.Font.GetGlyphPath(glyph.Id);
                    if (path is null || path.IsEmpty) throw new NotSupportedException("表单文字缺少可绘制的矢量字形。");
                    DrawPath(path, x, baseline);
                    if (_stream.Length > MaximumPath) throw new InvalidDataException("表单外观超出绘制预算。");
                }
                x += glyph.Width;
            }
        }

        private void DrawPath(SKPath path, double x, double baseline)
        {
            using var iterator = path.CreateRawIterator();
            Span<SKPoint> points = stackalloc SKPoint[4];
            while (true)
            {
                switch (iterator.Next(points))
                {
                    case SKPathVerb.Move: Point(points[0], "m"); break;
                    case SKPathVerb.Line: Point(points[1], "l"); break;
                    case SKPathVerb.Quad: Quad(points[0], points[1], points[2]); break;
                    case SKPathVerb.Conic:
                    {
                        var quads = SKPath.ConvertConicToQuads(points[0], points[1], points[2], iterator.ConicWeight(), 2);
                        for (int i = 0; i + 2 < quads.Length; i += 2)
                            Quad(quads[i], quads[i + 1], quads[i + 2]);
                        break;
                    }
                    case SKPathVerb.Cubic: Point(points[1]); Point(points[2]); Point(points[3], "c"); break;
                    case SKPathVerb.Close: _stream.Append("h\n"); break;
                    case SKPathVerb.Done: _stream.Append(path.FillType == SKPathFillType.EvenOdd ? "f*\n" : "f\n"); return;
                }
            }

            void Point(SKPoint point, string? operation = null)
            {
                Write(x + point.X);
                Write(baseline - point.Y);
                if (operation is not null) _stream.Append(operation).Append('\n');
            }

            void Quad(SKPoint a, SKPoint b, SKPoint c)
            {
                Point(new SKPoint((a.X + 2 * b.X) / 3, (a.Y + 2 * b.Y) / 3));
                Point(new SKPoint((c.X + 2 * b.X) / 3, (c.Y + 2 * b.Y) / 3));
                Point(c, "c");
            }
        }

        internal void Save(PdfFile file, PdfDictionary widget, ref int remainingBytes)
        {
            _stream.Append("Q\nEMC\nQ\n");
            if (_stream.Length > remainingBytes) throw new InvalidDataException("表单外观总量超出文件预算。");
            remainingBytes -= _stream.Length;
            var appearance = new PdfDictionary(file);
            var form = new PdfDictionary(file);
            form.Elements.SetName("/Type", "/XObject");
            form.Elements.SetName("/Subtype", "/Form");
            form.Elements.SetRectangle("/BBox", new PdfRectangle(new XPoint(0, 0), new XPoint(_width, _height)));
            form.Elements.SetValue("/Resources", new PdfDictionary(file));
            form.CreateStream(Encoding.ASCII.GetBytes(_stream.ToString()));
            file.Internals.AddObject(form);
            appearance.Elements.SetValue("/N", form.Reference!);
            widget.Elements.SetValue("/AP", appearance);
        }

        private void Rectangle(double x, double y, double w, double h, string operation)
        {
            Write(x); Write(y); Write(w); Write(h);
            _stream.Append("re ").Append(operation).Append('\n');
        }

        private void Write(double number) => _stream.Append(number.ToString("0.#####", CultureInfo.InvariantCulture)).Append(' ');

        public void Dispose()
        {
            foreach (var font in _fonts.Values) font.Dispose();
            foreach (var face in _fallback.Values.Distinct<SKTypeface>(ReferenceEqualityComparer.Instance))
                if (!ReferenceEquals(face, _primary)) face.Dispose();
        }

        private readonly record struct Glyph(SKFont Font, ushort Id, float Width, bool IsSpace);
    }

    private static (string Color, double Points) ParseDefaults(string? appearance)
    {
        if (appearance is not { Length: > 0 and <= 2048 }) return ("0 g\n", 0);
        string foreground = "0 g\n";
        double points = 0;
        var parts = appearance.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 1; i < parts.Length; i++)
        {
            if (parts[i] == "Tf" && Parse(parts[i - 1]) is { } size && size is >= 0 and <= 120) points = size;
            int channels = parts[i] switch { "g" => 1, "rg" => 3, "k" => 4, _ => 0 };
            if (channels == 0 || i < channels) continue;
            var values = parts[(i - channels)..i].Select(Parse).ToArray();
            if (values.All(value => value is >= 0 and <= 1)) foreground = Color(values.Select(value => value!.Value), channels, false);
        }
        return (foreground, points);
    }

    private static string? Color(PdfItem? item, bool stroke)
    {
        if (PdfEditableFile.Direct(item) is not PdfArray { Elements.Count: 1 or 3 or 4 } array) return null;
        var channels = array.Elements.Select(Number).ToArray();
        return channels.All(value => value is >= 0 and <= 1) ? Color(channels.Select(value => value!.Value), channels.Length, stroke) : null;
    }

    private static string Color(IEnumerable<double> channels, int count, bool stroke)
    {
        var operation = count switch { 1 => "g", 3 => "rg", _ => "k" };
        if (stroke) operation = operation.ToUpperInvariant();
        return string.Join(" ", channels.Select(value => value.ToString("0.#####", CultureInfo.InvariantCulture))) + " " + operation + "\n";
    }

    private static double? Number(PdfItem? item) => PdfEditableFile.Direct(item) switch
    {
        PdfReal value when double.IsFinite(value.Value) => value.Value,
        PdfInteger value => value.Value,
        _ => null
    };

    private static double? Parse(string value) => double.TryParse(value, NumberStyles.Float,
        CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? number : null;
}
