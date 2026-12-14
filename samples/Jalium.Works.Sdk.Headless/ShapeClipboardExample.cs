using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

internal static class ShapeClipboardExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        const string label = "交付计划";
        const string description = "发布评审节点";
        var card = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Rectangle, new(0, 0, 144, 72), "任务卡",
            Fill: "#D7ECD9", Stroke: "#497460", Text: label) { AlternateText = description };
        var dot = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Ellipse, new(160, 12, 48, 48), "状态",
            Fill: "#7355C6", Stroke: "#4F379B");
        var group = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Group, new(0, 0, 208, 72), "评审组合")
        {
            ChildSpace = new LogicalBounds(0, 0, 208, 72),
            Children = [card, dot]
        };
        using var sourceDocument = new MemoryStream();
        await using (var blank = WordSdk.Create())
            await blank.SaveCopyAsync(sourceDocument, Format.Docx, cancellationToken: token);
        sourceDocument.Position = 0;
        await using var word = await WordSdk.OpenAsync(sourceDocument, new WorksOpenOptions("source.docx"), token);
        var paragraph = WordSdk.GetDocument(word).Paragraphs[0];
        var wordPaste = WordSdk.PreviewPasteShape(word, paragraph.Id, new(group, []));
        if (!WordSdk.PasteShape(word, wordPaste, WorksPasteFormatting.KeepSource).Changed)
            throw new InvalidOperationException("Word did not commit the editable shape group.");
        var chart = new SlideChart(WorksheetChartKind.Line, "实际交付", ["试点", "上线"], [new("完成", [18, 35], "#7355C6")]);
        var chartDraft = WordSdk.PreviewPasteChart(word, paragraph.Id, new(chart, 320, 190, "交付走势", []));
        if (!WordSdk.PasteChart(word, chartDraft, WorksPasteFormatting.KeepSource).Changed)
            throw new InvalidOperationException("Word did not commit the editable chart.");
        using var document = new MemoryStream();
        var wordSave = await word.SaveCopyAsync(document, Format.Docx, cancellationToken: token);
        if (!wordSave.Preview.Notices.Any(notice => notice.Code == "DOC-PACKAGE-PRESERVED"))
            throw new InvalidOperationException("Word did not append the figures to the original package.");
        document.Position = 0;
        await using var loadedWord = await WordSdk.OpenAsync(document, new WorksOpenOptions("clipboard.docx"), token);
        var transfer = WorksClipboard.DecodeShape(WorksClipboard.EncodeShape(WordSdk.CopyShape(loadedWord, wordPaste.Shape.Id)));
        if (WorksClipboard.ShapeText(transfer) != label || transfer.Root.Children[0].AlternateText != description)
            throw new InvalidOperationException("The shape clipboard lost the label or alternative text.");
        var revisedChart = chart with
        {
            Title = "交付复盘", Kind = WorksheetChartKind.Column, ShowDataLabels = true,
            Categories = ["试点", "上线", "复盘"], Series = [new("完成", [18, null, 39], "#7355C6")]
        };
        if (!WordSdk.SetChart(loadedWord, chartDraft.FigureId, revisedChart).Changed)
            throw new InvalidOperationException("Word did not edit the reopened chart.");
        using var revisedWord = new MemoryStream();
        var wordEdit = await loadedWord.SaveCopyAsync(revisedWord, Format.Docx, cancellationToken: token);
        if (!wordEdit.Preview.Notices.Any(notice => notice.Code == "DOC-PACKAGE-PRESERVED"))
            throw new InvalidOperationException("Word did not update the embedded chart in place.");
        await VerifyWorkbookAsync(revisedWord, new(3, 1), "39", token);
        revisedWord.Position = 0;
        await using var editedWord = await WordSdk.OpenAsync(revisedWord, new WorksOpenOptions("revised.docx"), token);
        if (!revisedChart.HasSameData(WordSdk.GetChart(editedWord, chartDraft.FigureId)))
            throw new InvalidOperationException("Word lost the saved chart style or data.");

        using var sourcePresentation = new MemoryStream();
        await using (var blank = PowerPointSdk.Create())
            await blank.SaveCopyAsync(sourcePresentation, Format.Pptx, cancellationToken: token);
        sourcePresentation.Position = 0;
        await using var deck = await PowerPointSdk.OpenAsync(sourcePresentation, new WorksOpenOptions("source.pptx"), token);
        var slide = PowerPointSdk.GetDocument(deck).Slides[0];
        var slidePaste = PowerPointSdk.PreviewPasteShape(deck, slide.Id, transfer);
        if (!PowerPointSdk.PasteShape(deck, slidePaste, WorksPasteFormatting.KeepSource).Changed)
            throw new InvalidOperationException("PowerPoint did not commit the editable shape group.");
        var chartFromWord = WordSdk.CopyChart(editedWord, chartDraft.FigureId);
        var slideChart = PowerPointSdk.PreviewPasteChart(deck, slide.Id, chartFromWord);
        if (!PowerPointSdk.PasteChart(deck, slideChart, WorksPasteFormatting.KeepSource).Changed)
            throw new InvalidOperationException("PowerPoint did not commit the editable chart from Word.");
        using var presentation = new MemoryStream();
        var slideSave = await deck.SaveCopyAsync(presentation, Format.Pptx, cancellationToken: token);
        if (!slideSave.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-PRESERVED"))
            throw new InvalidOperationException("PowerPoint did not append the objects to the original package.");
        var officeChart = XNamespace.Get("http://schemas.openxmlformats.org/drawingml/2006/chart");
        var vendor = XNamespace.Get("urn:example:retained-chart-metadata");
        presentation.Position = 0;
        using (var zip = new ZipArchive(presentation, ZipArchiveMode.Update, leaveOpen: true))
        {
            var chartPart = FindChartPart(zip);
            XElement xml;
            using (var input = chartPart.Open()) xml = XElement.Load(input);
            xml.Add(new XElement(officeChart + "extLst", new XElement(officeChart + "ext", new XAttribute("uri", vendor.NamespaceName),
                new XElement(vendor + "note", "Original chart metadata"))));
            using var output = chartPart.Open();
            output.SetLength(0);
            xml.Save(output);
        }
        presentation.Position = 0;
        await using var loadedDeck = await PowerPointSdk.OpenAsync(presentation, new WorksOpenOptions("clipboard.pptx"), token);
        if (!revisedChart.HasSameData(PowerPointSdk.GetChart(loadedDeck, slide.Id, slideChart.ObjectId)))
            throw new InvalidOperationException("The chart did not reopen with its embedded data.");
        var deckChart = revisedChart with { Series = [revisedChart.Series[0] with { Values = [21, 25, null] }] };
        if (!PowerPointSdk.SetChart(loadedDeck, slide.Id, slideChart.ObjectId, deckChart).Changed)
            throw new InvalidOperationException("PowerPoint did not edit the imported chart values.");
        using var revisedPresentation = new MemoryStream();
        var deckEdit = await loadedDeck.SaveCopyAsync(revisedPresentation, Format.Pptx, cancellationToken: token);
        if (!deckEdit.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-PRESERVED"))
            throw new InvalidOperationException("PowerPoint did not preserve the imported chart package.");
        await VerifyWorkbookAsync(revisedPresentation, new(2, 1), "25", token);
        revisedPresentation.Position = 0;
        using (var zip = new ZipArchive(revisedPresentation, ZipArchiveMode.Read, leaveOpen: true))
        using (var input = FindChartPart(zip).Open())
        {
            var xml = XElement.Load(input);
            if (xml.Descendants(vendor + "note").Single().Value != "Original chart metadata" ||
                !xml.Descendants(officeChart + "numCache").Single().Descendants(officeChart + "v").Select(point => point.Value).SequenceEqual(["21", "25"]))
                throw new InvalidOperationException("PowerPoint did not preserve the chart extension and synchronize its cache.");
        }
        var fromSlide = PowerPointSdk.CopyShapes(loadedDeck, slide.Id, [slidePaste.Shape.Id]);
        if (fromSlide.Root.Children.Length != 2 || fromSlide.Root.Children[1].Fill != dot.Fill)
            throw new InvalidOperationException("The presentation lost the native group or source color.");

        await using var workbook = ExcelSdk.Create();
        var sheet = ExcelSdk.GetDocument(workbook).Sheets[0];
        var cell = new CellAddress(3, 2);
        var paste = ExcelSdk.PreviewPasteShape(workbook, sheet.Id, cell, fromSlide);
        if (!paste.RequiresConfirmation || !paste.Notices.Any(notice => notice.Code == "SHAPE-GROUP") ||
            !ExcelSdk.PasteShape(workbook, paste, WorksPasteFormatting.MatchDestination, acceptChanges: true).Changed)
            throw new InvalidOperationException("Excel did not confirm and insert the editable shapes.");
        var pasted = ExcelSdk.GetDocument(workbook).Sheets[0].Drawings;
        if (pasted.Length != 2 || pasted[0].Text != label || pasted[0].AlternateText != description ||
            pasted[0].Anchor.From.Cell != cell || pasted[0].Fill is null or 0xFFD7ECD9U)
            throw new InvalidOperationException("Excel lost the destination, theme choice, or graphic text.");
        if (!workbook.Undo() || !ExcelSdk.GetDocument(workbook).Sheets[0].Drawings.IsEmpty || !workbook.Redo())
            throw new InvalidOperationException("The worksheet shape paste did not undo as one command.");
        using var saved = new MemoryStream();
        await workbook.SaveCopyAsync(saved, Format.Xlsx, cancellationToken: token);
        saved.Position = 0;
        await using var loadedWorkbook = await ExcelSdk.OpenAsync(saved, new WorksOpenOptions("clipboard.xlsx"), token);
        var reopened = ExcelSdk.GetDocument(loadedWorkbook).Sheets[0].Drawings;
        if (!reopened.Select(shape => shape.Id).SequenceEqual(paste.DrawingIds) || reopened[1].Kind != WorksheetDrawingKind.Ellipse)
            throw new InvalidOperationException("The new shapes did not reopen as native worksheet drawing objects.");
        Console.WriteLine("WORKS_NATIVE_OBJECT_APPEND_SDK_OK");
        Console.WriteLine("WORKS_EMBEDDED_CHART_EDIT_SDK_OK");
        Console.WriteLine("WORKS_SHAPE_CLIPBOARD_SDK_OK");
    }

    private static ZipArchiveEntry FindChartPart(ZipArchive zip) => zip.Entries.Single(entry =>
        entry.FullName.Contains("/charts/", StringComparison.Ordinal) && entry.Name.EndsWith(".xml", StringComparison.Ordinal));

    private static async Task VerifyWorkbookAsync(MemoryStream package, CellAddress address, string expected, CancellationToken token)
    {
        package.Position = 0;
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        using var workbookStream = zip.Entries.Single(entry => entry.Name.EndsWith(".xlsx", StringComparison.Ordinal)).Open();
        await using var workbook = await ExcelSdk.OpenAsync(workbookStream, new WorksOpenOptions("chart-data.xlsx"), token);
        if (ExcelSdk.GetDocument(workbook).Sheets[0].Cells.GetValueOrDefault(address)?.Input != expected)
            throw new InvalidOperationException("The chart's embedded workbook did not retain the edited value.");
    }
}
