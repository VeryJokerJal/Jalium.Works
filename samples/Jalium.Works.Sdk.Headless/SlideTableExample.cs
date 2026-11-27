using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

internal static class SlideTableExample
{
    private const string Heading = "Delivery milestones";
    private const string Notes = "Review signed dates before presenting.";

    internal static async Task RunAsync(CancellationToken token)
    {
        var (deck, edit) = Create();
        await using var session = PowerPointSdk.FromDocument(deck);
        var result = session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "sdk-sample", [edit]));
        if (result.Revision != 1)
            throw new InvalidDataException("The slide table edit did not commit.");
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, DocumentFormat.Pptx, cancellationToken: token);
        copy.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions("milestones.pptx"), token);
        Verify(opened);

        var layout = await opened.LayoutAsync(cancellationToken: token);
        var cells = WorksLayout.GetAccessibilityTree(layout, 1, layout.Pages[0].Bounds).Children.Single(node => node.Role == LayoutRole.Table).Children;
        if (cells.Length != 9 || cells[0].Name != $"A1 {Heading}" ||
            (await DocumentOutput.FindPdfAsync(layout.FixedPagePdf, Heading, token)).IsDefaultOrEmpty)
            throw new InvalidDataException("The table layout did not expose its merged heading.");
        Console.WriteLine("Edited a slide table and reopened its PPTX and searchable PDF layout.");

        var slide = PowerPointSdk.GetDocument(opened).Slides[0];
        var updated = opened.ApplyCommands(new(opened.DocumentId, layout.Revision, Guid.NewGuid(), "sdk-sample",
            [new SetSlides([slide with { Notes = "Check the final copy." }])]));
        using var png = new MemoryStream();
        var image = await opened.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72), cancellationToken: token);
        if (image.Revision != updated.Revision || png.Length == 0 ||
            PowerPointSdk.GetPageRenderStatistics(opened) is not { RecordedPages: 1, ReusedPages: 1 })
            throw new InvalidDataException("The PNG export did not reuse the unchanged slide scene after editing notes.");
        Console.WriteLine("Reused a fixed presentation page across PDF and PNG revisions.");
    }

    internal static async Task RunRemoteAsync(WorksDocumentClient client, CancellationToken token)
    {
        var (deck, edit) = Create();
        await using var session = PowerPointSdk.FromDocument(deck);
        using var source = new MemoryStream();
        await session.SaveCopyAsync(source, DocumentFormat.Pptx, cancellationToken: token);
        source.Position = 0;
        var document = await client.ImportAsync(source, "milestones.pptx", Guid.NewGuid(), token);
        var result = await client.ApplyCommandsAsync(document.Id, new RemoteApplyRequest(document.CurrentVersion.Revision, Guid.NewGuid(), [edit]), token);
        using var copy = new MemoryStream();
        await client.DownloadAsync(document.Id, copy, result.Revision, token);
        copy.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions(result.Name, ReadOnly: true), token);
        Verify(opened);
        Console.WriteLine("Committed a slide table edit through the revision API.");
    }

    private static (PresentationDocument Deck, SetSlideTable Edit) Create()
    {
        var table = SlideTable.Create(3, 3, 480, 180);
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(90, 125, table.Width, table.Height),
            AlternateText: "Delivery timeline") { Table = table };
        var slide = DocumentFactory.CreateSlide() with { Objects = [item], Notes = Notes };
        var updated = table.WithCell(0, 0, table.Rows[0].Cells[0] with { Text = Heading, Alignment = ParagraphAlignment.Center })
            .Merge(new(0, 0, 1, 1)).InsertRow(3, 36);
        return (new PresentationDocument(Guid.NewGuid(), [slide]), new SetSlideTable(slide.Id, item.Id, updated));
    }

    private static void Verify(WorksSession session)
    {
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        var item = slide.Objects[0];
        if (slide.Notes != Notes || item.Bounds.Height != 216 || item.Table is not { RowCount: 4, ColumnCount: 3 } table ||
            !table.Merges.SequenceEqual([new SlideTableRange(0, 0, 1, 1)]) ||
            table.Rows[0].Cells[0] is not { Text: Heading, Alignment: ParagraphAlignment.Center })
            throw new InvalidDataException("The saved slide table changed its content, merge or geometry.");
    }
}
