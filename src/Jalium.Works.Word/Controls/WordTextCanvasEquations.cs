using Jalium.UI;
using Jalium.UI.Documents;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordTextCanvas
{
    private readonly Dictionary<Guid, (TextEquation Model, BitmapImage Image)> _equationPreviews = [];
    private readonly List<(Run Run, int Index, int Offset, TextEquation Model)> _equationPositions = [];
    private bool _hasEquations;

    internal void SetEquationPresence(bool present)
    {
        if (_hasEquations == present) return;
        _hasEquations = present;
        if (!present) ClearEquationPreviews();
        InvalidatePictures();
    }

    internal double? EquationSlotSize(TextEquation equation, double available)
    {
        if (GetEquationPreview(equation) is not { } bitmap) return null;
        if (_advancePerEm == 0)
        {
            var sample = new FormattedText(TextEquation.Anchor.ToString(), PictureFont, 32);
            _advancePerEm = TextMeasurement.MeasureText(sample) && sample.Width is > 8 and < 64 ? sample.Width / 32 : .9;
        }
        var size = EquationSize(bitmap);
        return Math.Min(Math.Max(size.Width / _advancePerEm, size.Height * .82), Math.Max(14, available / _advancePerEm - 4));
    }

    internal void ClearEquationPreviews()
    {
        foreach (var item in _equationPreviews.Values) item.Image.Dispose();
        _equationPreviews.Clear();
    }

    private BitmapImage? GetEquationPreview(TextEquation equation)
    {
        if (_equationPreviews.TryGetValue(equation.Id, out var cached))
        {
            if (cached.Model == equation) return cached.Image;
            cached.Image.Dispose();
            _equationPreviews.Remove(equation.Id);
        }
        try
        {
            if (_equationPreviews.Count >= 48)
            {
                var old = _equationPreviews.First();
                _equationPreviews.Remove(old.Key);
                old.Value.Image.Dispose();
            }
            var image = WordEditor.DecodeEquationPreview(equation.Expression, equation.Display ? 15 : 11.5, 164, 1.5);
            _equationPreviews.Add(equation.Id, (equation, image));
            return image;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    private void DrawEquationMarkers(DrawingContext context, Rect viewport)
    {
        if (_equationPositions.Count == 0 || viewport.IsEmpty) return;
        int from = LineOffset(viewport.Top, last: false) ?? 0;
        int to = LineOffset(viewport.Bottom, last: true) ?? int.MaxValue;
        if (from > to) (from, to) = (to, from);
        context.PushClip(new RectangleGeometry(viewport));
        try
        {
            foreach (var entry in _equationPositions)
            {
                if (entry.Offset < from) continue;
                if (entry.Offset > to) break;
                var pointer = entry.Index == 0 ? entry.Run.ContentStart : entry.Run.ContentStart.GetPositionAtOffset(entry.Index);
                if (pointer is null) continue;
                var slot = pointer.GetCharacterRect(LogicalDirection.Forward);
                if (!slot.IntersectsWith(viewport) || slot.Width <= 0 || slot.Height <= 0 || GetEquationPreview(entry.Model) is not { } image) continue;
                var desired = EquationSize(image);
                double scale = Math.Min(1, Math.Min(slot.Width / desired.Width, slot.Height / desired.Height));
                var bounds = new Rect(slot.Left, slot.Top + (slot.Height - desired.Height * scale) / 2, desired.Width * scale, desired.Height * scale);
                context.DrawImage(image, bounds, BitmapScalingMode.HighQuality);
            }
        }
        finally { context.Pop(); }
    }

    private static Size EquationSize(BitmapImage bitmap) => new(Math.Max(1, bitmap.PixelWidth / 2d * DipsPerPoint),
        Math.Max(1, bitmap.PixelHeight / 2d * DipsPerPoint));
}
