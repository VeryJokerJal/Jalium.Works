using System.Text;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal sealed class RotatedPdfTextAccumulator(bool recoverParagraphs = false)
    {
        private readonly StringBuilder _text = new(), _whitespace = new();
        private NativePdfTextGlyph? _previous;
        private bool _explicitBreak;

        internal int Length => _text.Length + _whitespace.Length;

        // Advances along a rotated glyph baseline belong to the current line, whether the page or the run rotated.
        internal void Add(NativePdfTextGlyph letter)
        {
            string value = letter.Value;
            if (string.IsNullOrEmpty(value)) return;
            if (string.IsNullOrWhiteSpace(value))
            {
                _whitespace.Append(value);
                _explicitBreak |= value.AsSpan().IndexOfAny('\r', '\n') >= 0;
                return;
            }
            if (_previous is { } previous && !_explicitBreak && previous.Value[^1] is not ('\r' or '\n'))
            {
                var (newLine, gap) = Separation(previous, letter);
                if (newLine)
                {
                    _text.AppendLine();
                    if (recoverParagraphs && BaselineDistance(previous, letter) > 1.6 * Math.Max(previous.PointSize, letter.PointSize))
                        _text.AppendLine();
                }
                else if (_whitespace.Length > 0) _text.Append(_whitespace);
                else if (gap && !(EastAsianSearch(previous.Value[^1]) && EastAsianSearch(value[0]))) _text.Append(' ');
            }
            else _text.Append(_whitespace);
            _text.Append(value);
            _whitespace.Clear();
            _explicitBreak = false;
            _previous = letter;
        }

        internal string Read() => _text.Append(_whitespace).ToString();

        private static double BaselineDistance(NativePdfTextGlyph previous, NativePdfTextGlyph next)
        {
            double dx = previous.End.X - previous.Start.X, dy = previous.End.Y - previous.Start.Y;
            double length = double.Hypot(dx, dy);
            return length > .01 ? Math.Abs((next.Start.X - previous.Start.X) * dy -
                (next.Start.Y - previous.Start.Y) * dx) / length : 0;
        }
    }
}
