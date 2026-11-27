using System.Collections.Immutable;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    internal static bool TryReadLayoutSizes(ReadOnlyMemory<byte> bytes,
        out ImmutableArray<(double Width, double Height)> sizes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        sizes = default;
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        try
        {
            var reader = new NativePdfStructure(bytes, token, allowPageUnits: true);
            var document = reader.Read();
            foreach (int number in reader._visited)
            {
                var node = reader._pageObjects[number];
                if (node.TryGetValue("MediaBox", out var media)) _ = reader.ReadOrderedLayoutBox(media);
            }
            var result = ImmutableArray.CreateBuilder<(double Width, double Height)>(document.Pages.Length);
            for (int index = 0; index < document.Pages.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var page = document.Pages[index];
                var fields = reader.GetPageObject(reader._pageReferences[index]);
                var area = page.MediaBox;
                // Existing SDK page sizes use a crop declared on the page and report
                // unscaled coordinates even if the page declares a UserUnit.
                if (fields.TryGetValue("CropBox", out var crop))
                {
                    var box = reader.ReadOrderedLayoutBox(crop);
                    area = new(Math.Max(area.Left, box.Left), Math.Max(area.Bottom, box.Bottom),
                        Math.Min(area.Right, box.Right), Math.Min(area.Top, box.Top));
                }
                double width = area.Right - area.Left, height = area.Top - area.Bottom;
                if (width <= 0 || height <= 0) return false;
                result.Add(page.Rotation is 90 or 270 ? (height, width) : (width, height));
            }
            sizes = result.MoveToImmutable();
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    private NativePdfBox ReadOrderedLayoutBox(NativePdfValueRange range)
    {
        var cursor = OpenPageValue(range, out bool indirect);
        cursor.OpenArray();
        double left = cursor.ReadReal(), bottom = cursor.ReadReal(), right = cursor.ReadReal(), top = cursor.ReadReal();
        if (left >= right || bottom >= top || !cursor.TryCloseArray()) throw Invalid();
        FinishPageValue(ref cursor, indirect);
        return new(left, bottom, right, top);
    }
}
