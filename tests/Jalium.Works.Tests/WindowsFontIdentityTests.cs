using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class WindowsFontIdentityTests
{
    [Fact]
    public void ResolvesTheExactSystemFamilyAndStyleForTheLocalCatalog()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string family = "Segoe UI";
        var catalog = InstalledOpenTypeFontCatalog.Shared;
        var regular = Assert.IsType<InstalledOpenTypeFontMatch>(catalog.Match(family, false, false)).Font;
        var bold = Assert.IsType<InstalledOpenTypeFontMatch>(catalog.Match(family, true, false)).Font;

        Assert.True(WindowsFontIdentity.Matches(family, false, false, regular, out var resolved));
        Assert.Equal(family, resolved);
        Assert.True(WindowsFontIdentity.Matches(family, true, false, bold, out _));
        Assert.False(WindowsFontIdentity.Matches(family, true, false, regular, out _));
        Assert.False(WindowsFontIdentity.Matches("Jalium Uninstalled Fixture Font", false, false, regular, out _));
        Assert.False(WindowsFontIdentity.Matches(family + "\0Suffix", false, false, regular, out _));
    }

    [Fact]
    public void DistinguishesSeparateFacesInTheSameSystemCollectionFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var catalog = InstalledOpenTypeFontCatalog.Shared;
        var regular = catalog.Match("Cambria", false, false)?.Font;
        var math = catalog.Match("Cambria Math", false, false)?.Font;
        if (regular is null || math is null) return;

        Assert.True(WindowsFontIdentity.Matches("Cambria", false, false, regular, out _));
        Assert.True(WindowsFontIdentity.Matches("Cambria Math", false, false, math, out _));
        Assert.NotEqual(regular.CollectionIndex, math.CollectionIndex);
        Assert.False(WindowsFontIdentity.Matches("Cambria", false, false, math, out _));
        Assert.False(WindowsFontIdentity.Matches("Cambria Math", false, false, regular, out _));
    }
}
