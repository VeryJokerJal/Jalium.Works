using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class StructuredFileExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        await VerifyCleanupAsync(token);
        await VerifySlideActionAsync(token);
    }

    private static async Task VerifyCleanupAsync(CancellationToken token)
    {
        await using var session = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        byte[] gb18030 = [0xd6, 0xd0, 0xce, 0xc4, 9, 48, 48, 49, 9, 52, 50];
        var preview = ExcelSdk.PreviewDelimitedBytes(session, sheet.Id, new(0, 0), gb18030,
            WorksheetTextEncoding.Gb18030, new('\t', WorksheetTextInference.SafeTypes));
        var idempotency = Guid.NewGuid();
        var saved = ExcelSdk.ApplyCleanup(session, preview, idempotency, "sdk-sample");
        if (!saved.Changed || ExcelSdk.ApplyCleanup(session, preview, idempotency, "sdk-sample").Revision != saved.Revision)
            throw new InvalidDataException("The cleanup preview produced an inconsistent revision.");
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, DocumentFormat.Xlsx, cancellationToken: token);
        stream.Position = 0;
        await using var copy = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("cleanup.xlsx"), token);
        var cells = ExcelSdk.GetDocument(copy).Sheets[0].Cells;
        if (cells[new(0, 0)].Input != "中文" || cells[new(0, 1)] is not { Input: "001", ValueKind: CellValueKind.Text } ||
            cells[new(0, 2)] is not { Input: "42", ValueKind: CellValueKind.Number })
            throw new InvalidDataException("Excel data cleanup changed decoded text or inferred the wrong value types.");
        Console.WriteLine("Reopened an XLSX cleanup preview with decoded text and leading zeroes.");
    }

    private static async Task VerifySlideActionAsync(CancellationToken token)
    {
        var target = new Slide(Guid.NewGuid(), null, [], Hidden: true);
        var action = new SlideAction(SlideActionKind.Slide, target.Id, ScreenTip: "Open the appendix");
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(36, 28, 140, 60)) { ClickAction = action };
        var source = new Slide(Guid.NewGuid(), null, [shape]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [source, target]));
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, DocumentFormat.Pptx, cancellationToken: token);
        stream.Position = 0;
        await using var copy = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions("jump.pptx"), token);
        var deck = PowerPointSdk.GetDocument(copy);
        if (deck.Slides[0].Objects.Single().ClickAction != action || deck.Slides[1] is not { Hidden: true } ||
            deck.Slides[1].Id != target.Id)
            throw new InvalidDataException("The PPTX action lost its stable slide target.");
        Console.WriteLine("Reopened a PPTX click action targeting a hidden slide.");
    }
}
