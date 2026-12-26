using System.Text;
using System.Xml.Linq;
using Jalium.Works.Visio;

internal static class VisioDrawingExample
{
    internal static async Task<int> VerifyAsync(CancellationToken token)
    {
        var folder = Directory.CreateTempSubdirectory("works-diagram-sample-");
        try
        {
            var file = Path.Combine(folder.FullName, "orders.jdiagram");
            var workspace = await VisioSdk.OpenOrCreateAsync(file, "采购", DiagramTemplate.Flowchart, token);
            var basis = workspace.Current;
            var page = basis.Pages[0];
            var item = page.Shapes.Single(shape => shape.Label == "核对预算");
            var draft = VisioSdk.Move(basis, page.Id, item.Id, new(231, 206));
            var edited = await workspace.ApplyAsync(draft, token);
            var connection = VisioSdk.GetScene(edited, page.Id, token: token).Routes
                .Single(route => route.Connector.From.ShapeId == item.Id);
            if (connection.Points[0].X != 359 || connection.Points[0].Y != 233)
                throw new InvalidDataException("A moved node lost its glued endpoint.");
            var layout = VisioSdk.PlanLayout(edited, page.Id, token: token);
            if (!layout.CanApply) throw new InvalidDataException("The sample layout cannot be applied.");
            var laidOut = await workspace.ApplyAsync(layout.Draft, token);
            var back = await workspace.UndoAsync(laidOut.Revision, token);
            if (back.Pages[0] != edited.Pages[0]) throw new InvalidDataException("Layout undo failed.");

            var drawing = await VisioSdk.OpenAsync(file, token);
            if (drawing.Current.Id != basis.Id || drawing.Current.Revision != back.Revision ||
                !VisioSdk.Serialize(back, token).SequenceEqual(VisioSdk.Serialize(drawing.Current, token)))
                throw new InvalidDataException("Reopening the drawing changed its identity or revision.");
            var svg = XElement.Parse(Encoding.UTF8.GetString(VisioSdk.RenderSvg(drawing.Current, page.Id, token)));
            if (svg.Name.LocalName != "svg" || !svg.Value.Contains("核对预算", StringComparison.Ordinal))
                throw new InvalidDataException("SVG export did not contain the expected shape.");
            var pdf = await VisioSdk.RenderPdfAsync(drawing.Current, token: token);
            if (pdf.PageCount != 1 || !pdf.Bytes.AsSpan().StartsWith("%PDF-"u8))
                throw new InvalidDataException("PDF export did not contain the diagram page.");
            var migration = VisioSdk.PreviewMigration(VisioPackageFixture.Drawing(macro: true), DiagramImportFormat.Vsdm, token);
            if (!migration.CanSave || !migration.RequiresConfirmation || migration.Draft?.Pages.Length != 2 ||
                !migration.Issues.Any(i => i.Code == "VBA") || migration.Draft.Pages[0].Connectors.Length != 1)
                throw new InvalidDataException("The import preview lost a page, connection or compatibility warning.");
            string imported = Path.Combine(folder.FullName, "imported.jdiagram");
            await migration.SaveCopyAsync(imported, true, token);
            var restored = await VisioSdk.OpenAsync(imported, token);
            var first = restored.Current.Pages[0];
            if (!first.Shapes[0].SourceFormulas.Any(f => f.Expression == "GUARD(2 in)") ||
                !VisioSdk.ComparePage(migration.Draft, restored.Current, first.Id).IsEmpty)
                throw new InvalidDataException("The converted diagram changed on reopen.");
            Console.WriteLine("WORKS_VISIO_SDK_OK");
            return 0;
        }
        finally { folder.Delete(true); }
    }
}
