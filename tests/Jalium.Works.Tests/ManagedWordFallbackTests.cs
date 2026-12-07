using System.Runtime.Versioning;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class ManagedWordFallbackTests
{
    [Fact]
    public async Task DefaultAndExplicitLatinFacesUseTheVerifiedHanFallbackWithTheSameLayout()
    {
        if (!OperatingSystem.IsWindows() ||
            !TryExpectedFace("Segoe UI", false, out var regular) || !TryExpectedFace("Arial", true, out var bold)) return;

        const string marker = "中文正文";
        var paragraphs = new[]
        {
            new TextParagraph(Guid.NewGuid(), [new TextRun($"Proposal {marker}，申请顺利。")]),
            new TextParagraph(Guid.NewGuid(), [new TextRun("Budget 资料审批。", new TextFormat("Arial", Bold: true))])
        };
        var document = new TextDocument(Guid.NewGuid(), [..paragraphs], new(280, 140, 20, 20, 20, 20));
        var settings = new FixedPageSettings(new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero), "zh-CN", "UTC");
        var output = await DocumentOutput.RenderPdfWithEnvironmentAsync(new(2, document), "Fallback", settings);
        Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, output.RendererVersion);
        Assert.Contains(marker, await DocumentOutput.ReadPdfTextAsync([..output.Bytes], 1));
        Assert.Single(await DocumentOutput.FindPdfAsync([..output.Bytes], marker));
        var fonts = output.Environment!.Fonts;
        var fallback = fonts.Where(font => font.Issues == FixedPageFontIssue.GlyphFallback).ToArray();
        Assert.Equal(2, fallback.Length);
        Assert.Contains(fallback, font => font.RequestedFamily is null && !font.RequestedBold && font.Fingerprint == regular.Fingerprint &&
            font.ResolvedFamily == regular.Family && font.MissingCodePoints.IsEmpty);
        Assert.Contains(fallback, font => font.RequestedFamily == "Arial" && font.RequestedBold && font.Fingerprint == bold.Fingerprint &&
            font.ResolvedFamily == bold.Family && font.MissingCodePoints.IsEmpty);

        var reference = await DocumentOutput.RenderPdfWithEnvironmentAsync(
            new(2, document with { PageDecorations = new TextPageDecorations() }), "Fallback", settings);
        Assert.NotEqual(output.RendererVersion, reference.RendererVersion);
        Assert.Equal(reference.PageCount, output.PageCount);
        using var actual = PdfReader.Open(output.Bytes);
        using var legacy = PdfReader.Open(reference.Bytes);
        var rendered = actual.GetPage(1).Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
        var expected = legacy.GetPage(1).Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
        Assert.Equal(expected.Select(letter => letter.Value), rendered.Select(letter => letter.Value));
        foreach (var (oldLetter, newLetter) in expected.Zip(rendered))
        {
            Assert.InRange(newLetter.StartBaseLine.X - oldLetter.StartBaseLine.X, -.05, .05);
            Assert.InRange(newLetter.StartBaseLine.Y - oldLetter.StartBaseLine.Y, -.05, .05);
        }
    }

    [Fact]
    public async Task AStyleSimulatedByWindowsUsesTheEstablishedPath()
    {
        if (!OperatingSystem.IsWindows() || !WindowsFontIdentity.TryMapFallback("Segoe UI", false, true, "zh-CN", new Rune('中'), out var fallback) ||
            fallback.Simulations == 0) return;
        var paragraph = new TextParagraph(Guid.NewGuid(), [new TextRun("模拟中文", new TextFormat(Italic: true))]);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new());
        var output = await DocumentOutput.RenderPdfAsync(new(1, document), "Fallback");
        Assert.NotEqual(DocumentOutput.NativeWordManagedPdfVersion, output.RendererVersion);
        Assert.Contains("模拟中文", await DocumentOutput.ReadPdfTextAsync([..output.Bytes], 1));
    }

    [SupportedOSPlatform("windows")]
    private static bool TryExpectedFace(string primary, bool bold, out (string Family, FixedPageFontFingerprint Fingerprint) result)
    {
        result = default;
        var catalog = InstalledOpenTypeFontCatalog.Shared;
        if (!catalog.IsComplete || !WindowsFontIdentity.TryMapFallback(primary, bold, false, "zh-CN", new Rune('中'), out var mapped) ||
            mapped.Scale != 1 || mapped.Simulations != 0 ||
            catalog.FindWindowsFace(mapped.Path, mapped.CollectionIndex) is not { CanReadOutlines: true, IsVariable: false } candidate ||
            !candidate.TryOpen(out _, out var fingerprint)) return false;
        result = (mapped.Family, fingerprint);
        return true;
    }
}
