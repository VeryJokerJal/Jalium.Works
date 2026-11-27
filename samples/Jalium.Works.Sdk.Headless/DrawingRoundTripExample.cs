using System.Numerics;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class DrawingRoundTripExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        await VerifyWordAsync(directory, token);
        await VerifyExcelAsync(directory, token);
        Console.WriteLine("NATIVE_DRAWING_ROUNDTRIP_OK");
        return 0;
    }

    private static async Task VerifyWordAsync(string directory, CancellationToken token)
    {
        var paragraph = TextParagraph.Create("Shipping plan body text.");
        var node = new TextFigureNode(Guid.NewGuid(), TextFigureKind.TextBox, new(20, 6, 106, 34),
            Text: "Cold storage", Fill: "#E2ECE4", Rotation: -8);
        var group = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Group, new(0, 0, 170, 62), Rotation: 24)
        {
            ChildSpace = new(0, 0, 144, 52),
            Children = [node, new(Guid.NewGuid(), TextFigureKind.Ellipse, new(126, 25, 18, 14), Fill: "#39755B")]
        };
        var figure = new TextFigure(paragraph.Id, new(X: 125, Y: 120, Wrap: TextPictureWrap.InFrontOfText), group);
        await using var text = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new()) { Figures = [figure] });
        string path = Path.Combine(directory, "Grouped.docx");
        await text.SaveAsync(path, cancellationToken: token);
        await using var reopened = await WordSdk.OpenAsync(path, token);
        var drawing = WordSdk.GetFigures(reopened).Single();
        var layout = await WordSdk.LayoutFiguresAsync(reopened, cancellationToken: token);
        var placed = layout.Placements.Single();
        var leaf = TextFigureGeometry.Flatten(drawing.Root, placed.X, placed.Y).First();
        var hit = Vector2.Transform(new((float)leaf.Node.Frame.Width / 2, (float)leaf.Node.Frame.Height / 2), leaf.Transform);
        if (drawing.Root.Id != group.Id || drawing.Root.Children.Length != 2 ||
            layout.HitTest(1, hit.X, hit.Y) != new WordFigureHit(group.Id, node.Id))
            throw new InvalidDataException("The grouped DOCX did not preserve shape identity and hit geometry.");
        await using var pdf = File.Create(Path.Combine(directory, "Grouped.pdf"));
        await reopened.ExportAsync(pdf, "Grouped figures", cancellationToken: token);
    }

    private static async Task VerifyExcelAsync(string directory, CancellationToken token)
    {
        await using var workbook = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(workbook).Sheets.Single();
        Guid id = Guid.NewGuid();
        var anchor = new WorksheetChartAnchor(new(new(2, 1)), new WorksheetChartMarker(new(4, 4)));
        var drawing = new WorksheetDrawing(id, "Review label", WorksheetDrawingKind.TextBox, anchor)
        {
            Text = "Include current totals", Fill = 0xFFE0EADF, Rotation = 23
        };
        ExcelSdk.SetDrawing(workbook, sheet.Id, id, drawing);
        var after = workbook.GetSnapshot();
        workbook.ApplyCommands(new(workbook.DocumentId, after.Revision, Guid.NewGuid(), "drawing-sample",
            [new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 3, 2)]));
        string path = Path.Combine(directory, "Anchored.xlsx");
        await workbook.SaveAsync(path, cancellationToken: token);
        await using var reopened = await ExcelSdk.OpenAsync(path, token);
        sheet = ExcelSdk.GetDocument(reopened).Sheets.Single();
        var stored = ExcelSdk.GetDrawings(reopened, sheet.Id).Single();
        var bounds = new WorksheetGridLayout(sheet).ChartBounds(stored.Anchor);
        if (stored.Id != id || stored.Text != drawing.Text || stored.Rotation != drawing.Rotation ||
            stored.Anchor.From.Cell.Row != 2 || stored.Anchor.To?.Cell.Row != 6 ||
            ExcelSdk.HitTestDrawing(reopened, sheet.Id, bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2)?.Id != id)
            throw new InvalidDataException("The XLSX did not preserve the drawing and its revised cell anchors.");
        await using var png = File.Create(Path.Combine(directory, "Anchored.png"));
        await reopened.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 96), cancellationToken: token);
    }
}
