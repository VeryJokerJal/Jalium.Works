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

        using var sourcePresentation = new MemoryStream();
        await using (var blank = PowerPointSdk.Create())
            await blank.SaveCopyAsync(sourcePresentation, Format.Pptx, cancellationToken: token);
        sourcePresentation.Position = 0;
        await using var deck = await PowerPointSdk.OpenAsync(sourcePresentation, new WorksOpenOptions("source.pptx"), token);
        var slide = PowerPointSdk.GetDocument(deck).Slides[0];
        var slidePaste = PowerPointSdk.PreviewPasteShape(deck, slide.Id, transfer);
        if (!PowerPointSdk.PasteShape(deck, slidePaste, WorksPasteFormatting.KeepSource).Changed)
            throw new InvalidOperationException("PowerPoint did not commit the editable shape group.");
        var chartFromWord = WordSdk.CopyChart(loadedWord, chartDraft.FigureId);
        var slideChart = PowerPointSdk.PreviewPasteChart(deck, slide.Id, chartFromWord);
        if (!PowerPointSdk.PasteChart(deck, slideChart, WorksPasteFormatting.KeepSource).Changed)
            throw new InvalidOperationException("PowerPoint did not commit the editable chart from Word.");
        using var presentation = new MemoryStream();
        var slideSave = await deck.SaveCopyAsync(presentation, Format.Pptx, cancellationToken: token);
        if (!slideSave.Preview.Notices.Any(notice => notice.Code == "PPT-PACKAGE-PRESERVED"))
            throw new InvalidOperationException("PowerPoint did not append the objects to the original package.");
        presentation.Position = 0;
        await using var loadedDeck = await PowerPointSdk.OpenAsync(presentation, new WorksOpenOptions("clipboard.pptx"), token);
        if (!chart.HasSameData(PowerPointSdk.GetChart(loadedDeck, slide.Id, slideChart.ObjectId)))
            throw new InvalidOperationException("The chart did not reopen with its embedded data.");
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
        Console.WriteLine("WORKS_SHAPE_CLIPBOARD_SDK_OK");
    }
}
