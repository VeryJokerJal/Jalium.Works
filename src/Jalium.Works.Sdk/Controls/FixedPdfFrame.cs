using Jalium.UI;
using Jalium.UI.Media.Imaging;

namespace Jalium.Works.Sdk.UI;

internal sealed record FixedPdfFrame(Size DisplaySize, DecodedImage Image)
{
    internal double Zoom { get; init; } = 1;
}
