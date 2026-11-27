using Jalium.Works.Output;
using SkiaSharp;

namespace Jalium.Works.Tests;

public sealed class FixedPageColorTests
{
    [Fact]
    public void PackedTextColorsMatchCompatibilityColorParsing()
    {
        const uint fallback = 0x71234567;
        string?[] values =
        [
            null, "", "red", "transparent", "#abc", "#f234", "#D4E5F6", "#00d4e5f6", "#8c123456",
            "1234", "112233", "11223344", "  ##8c123456\t ", "#   123", "# abc", "#ABCDE",
            "#ABGDDD", "0x112233", "#-12345", "##"
        ];
        foreach (var value in values)
        {
            uint expected = value is not null && SKColor.TryParse(value, out var legacy) ? (uint)legacy : fallback;
            Assert.True(expected == FixedPageColor.Parse(value, fallback), $"Parsed color '{value}' differs.");
        }
    }
}
