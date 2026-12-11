using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class PngPreflightExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(20, 16, 40, 32), Fill: "#31527F");
        var slide = new Slide(Guid.NewGuid(), "#ECECE4", [shape]);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide], 160, 96);
        await using var session = PowerPointSdk.FromDocument(deck);
        var crop = new LogicalBounds(12, 8, 60, 40);
        var options = new PngPageOptions(Dpi: 144, Clip: crop);
        var plan = await session.PreflightPagePngAsync(options, cancellationToken: token);
        if (plan.DocumentId != deck.Id || plan.Options.CalculationTime is null ||
            plan.RendererVersion != "works-png-graphics-1" || (plan.PageWidth, plan.PageHeight) != (160, 96) ||
            plan.Image != new PngPageReceipt(0, 1, 144, 120, 80, crop, PngBackground.Document))
            throw new InvalidDataException("PNG preflight did not report the frozen presentation geometry and renderer.");

        using var reference = new MemoryStream();
        await session.RenderPagePngAsync(reference, plan.Options, revision: 0, cancellationToken: token);
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "png-preflight-sample",
            [new SetSlides([slide with { Background = "#A7BE77" }])]));
        using var frozen = new MemoryStream();
        var retained = await session.RenderPagePngWithPreflightAsync(frozen, plan, token);
        if (retained != plan.Image || !reference.ToArray().AsSpan().SequenceEqual(frozen.ToArray()))
            throw new InvalidDataException("PNG rendering changed the preflight geometry or used the edited revision.");

        await using var unrelated = PowerPointSdk.FromDocument(deck with { Id = Guid.NewGuid() });
        using var rejected = new MemoryStream();
        bool caught = false;
        try { await unrelated.RenderPagePngWithPreflightAsync(rejected, plan, token); }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "REVISION_CONFLICT") { caught = true; }
        if (!caught || rejected.Length != 0)
            throw new InvalidDataException("Mismatched PNG preflight changed an output stream.");

        var presentationPrint = PowerPointSdk.PreparePrint(session,
            new() { Paper = new(220, 160), Margins = new(8, 12, 8, 12) }, revision: 0);
        var printPlan = await presentationPrint.PreflightPagePngAsync(options, token);
        using var print = new MemoryStream();
        if (printPlan.RendererVersion != "works-png-presentation-print-1" ||
            (printPlan.PageWidth, printPlan.PageHeight) != (220d, 160d) ||
            await presentationPrint.RenderPagePngAsync(print, printPlan.Options, token) != printPlan.Image)
            throw new InvalidDataException("Presentation print preflight did not use the frozen paper geometry.");

        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(),
            [TextParagraph.Create("Cropped print proof")], new PageSetup(180, 108, 16, 16, 16, 16)));
        var wordPrint = await WordSdk.OpenPrintJobAsync(word, new() { Paper = new(200, 120), Margin = 10 }, cancellationToken: token);
        var wordPlan = await wordPrint.PreflightPagePngAsync(options, token);
        using var wordImage = new MemoryStream();
        if (wordPlan.RendererVersion != "works-png-word-print-1" || (wordPlan.PageWidth, wordPlan.PageHeight) != (200d, 120d) ||
            await wordPrint.RenderPagePngAsync(wordImage, wordPlan.Options, token) != wordPlan.Image)
            throw new InvalidDataException("Word print preflight did not describe the imposed page.");

        Console.WriteLine("WORKS_PNG_PREFLIGHT_OK");
    }
}
