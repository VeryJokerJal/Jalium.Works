using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; cancellation.Cancel(); };
var token = cancellation.Token;

if (args is ["--verify-custom-functions"])
    return await ExcelCustomFunctionExample.VerifyAsync(token);
if (args is ["--verify-device-sessions", var sessionService])
    return await DeviceSessionExample.VerifyAsync(new Uri(sessionService), token);
if (args is ["--verify-render-caches"])
    return await RenderCacheExample.VerifyAsync(token);
if (args is ["--verify-presentation-protection"])
    return await PresentationProtectionSample.VerifyAsync(token);
if (args is ["--verify-project-schedule"])
    return await ProjectScheduleSample.VerifyAsync(token);
if (args is ["--verify-diagram"])
    return await VisioDrawingExample.VerifyAsync(token);
if (args is ["--word-columns-sample", var columnsOutput])
    return await WordColumnsExample.RunAsync(columnsOutput, token);
if (args is ["--word-page-typography-sample", var wordTypographyOutput])
    return await WordPageTypographyExample.RunAsync(wordTypographyOutput, token);
if (args is ["--word-document-fonts-sample", var wordFontsOutput])
    return await WordDocumentFontsExample.RunAsync(wordFontsOutput, token);
if (args is ["--word-document-html-sample", var wordHtmlOutput])
    return await WordDocumentHtmlExample.RunAsync(wordHtmlOutput, token);
if (args is ["--word-equations-sample", var wordEquationsOutput])
    return await WordEquationsExample.RunAsync(wordEquationsOutput, token);
if (args is ["--word-content-controls-sample", var wordContentOutput])
    return await WordContentControlsExample.RunAsync(wordContentOutput, token);
if (args is ["--word-editing-protection-sample", var wordProtectionOutput])
    return await WordEditingProtectionExample.RunAsync(wordProtectionOutput, token);
if (args is ["--word-mail-merge-sample", var mailMergeOutput])
    return await WordMailMergeExample.RunAsync(mailMergeOutput, token);
if (args is ["--word-mailing-sample", var mailingOutput])
    return await WordMailingExample.RunAsync(mailingOutput, token);
if (args is ["--word-chart-sample", var chartOutput])
    return await WordChartExample.RunAsync(chartOutput, token);
if (args is ["--excel-chart-format-sample", var excelChartOutput])
    return await ExcelChartFormatExample.RunAsync(excelChartOutput, token);
if (args is ["--excel-external-link-sample", var excelExternalOutput])
    return await ExcelExternalLinkExample.RunAsync(excelExternalOutput, token);
if (args is ["--excel-lookup-arrays-sample", var excelLookupOutput])
    return await ExcelLookupArraysExample.RunAsync(excelLookupOutput, token);
if (args is ["--excel-reference-style-sample", var excelReferenceOutput])
    return await ExcelReferenceStyleExample.RunAsync(excelReferenceOutput, token);
if (args is ["--excel-displayed-precision-sample", var displayedPrecisionOutput])
    return await ExcelDisplayedPrecisionExample.RunAsync(displayedPrecisionOutput, token);
if (args is ["--excel-quick-fill"])
{
    await ExcelQuickFillExample.VerifyAsync(token);
    return 0;
}
if (args is ["--excel-xlsb"])
    return await ExcelXlsbExample.VerifyAsync(token);
if (args is ["--excel-data-connection-sample", var dataConnectionOutput])
    return await ExcelDataConnectionExample.RunAsync(dataConnectionOutput, token);
if (args is ["--slide-connectors"])
{
    await SlideConnectorExample.VerifyAsync(token);
    return 0;
}
if (args is ["--slide-equations"])
{
    await SlideEquationExample.VerifyAsync(token);
    return 0;
}
if (args is ["--slide-vectors"])
{
    await SlideVectorExample.VerifyAsync(token);
    return 0;
}
if (args is ["--source-pdf-png"])
{
    await SourcePdfPngExample.VerifyAsync(token);
    return 0;
}
if (args is ["--pdf-text-recovery-sample", var recoveryOutput])
    return await PdfTextRecoveryExample.VerifyAsync(recoveryOutput, token);
if (args is ["--pdf-search-sample", var searchFixture])
    return await PdfSearchExample.VerifyAsync(searchFixture, token);
if (args is ["--pdf-archive-sample", var archiveOutput])
    return await PdfArchiveExample.VerifyAsync(archiveOutput, token);
if (args is ["--pdf-tagged-sample", var taggedOutput])
    return await PdfTaggedExample.VerifyAsync(taggedOutput, token);
if (args is ["--pdf-content-edit-sample", var editedPdfOutput])
    return await PdfContentEditExample.RunAsync(editedPdfOutput, token);
if (args is ["--notes-workspace-sample", var notesOutput])
    return await NotesWorkspaceExample.RunAsync(notesOutput, token);
if (args is ["--mail-workspace-sample", var mailOutput])
    return await MailWorkspaceExample.RunAsync(mailOutput, token);
if (args is ["--contacts-workspace-sample", var contactsOutput])
    return await ContactsExample.RunAsync(contactsOutput, token);
if (args is ["--tasks-workspace-sample", var tasksOutput])
    return await TasksWorkspaceExample.RunAsync(tasksOutput, token);
if (args is ["--office-authoring-sample", var authoringOutput])
    return await OfficeAuthoringExample.RunAsync(authoringOutput, token);
if (args is ["--drawing-roundtrip-sample", var drawingOutput])
    return await DrawingRoundTripExample.RunAsync(drawingOutput, token);

if (args is ["--file-space", var fileSpaceAddress])
    return await FileSpaceExample.RunAsync(fileSpaceAddress, token);
if (args is ["--remote", var address])
    return await RemoteExample.RunAsync(address, null, token);
if (args is ["--remote", var storedAddress, "--credential-profile", var profile])
    return await RemoteExample.RunAsync(storedAddress, profile, token);
if (args is ["--pdf-signatures", var pdfPathToCheck])
    return await PdfSignatureExample.RunAsync(pdfPathToCheck, token);
if (args is ["--pdf-annotations", var annotationInput, var annotationOutput])
{
    await using var input = await PdfSdk.OpenAsync(annotationInput, token);
    await using var output = new FileStream(annotationOutput, FileMode.CreateNew, FileAccess.Write);
    await PdfAnnotationExample.VerifyAsync(PdfSdk.GetDocument(input), output, token);
    return 0;
}
if (args is ["--pdf-form-sample", var blankForm, var filledForm])
{
    await PdfFormExample.VerifyAsync(blankForm, filledForm, token);
    return 0;
}
if (args is ["--pdf-protection-sample", var protectedPdf])
{
    await PdfProtectionExample.VerifyAsync(protectedPdf, token);
    return 0;
}

await using var session = ExcelSdk.Create();
var snapshot = session.GetSnapshot();
var sheet = ExcelSdk.GetDocument(session, snapshot.Revision).Sheets[0];
var first = new CellAddress(0, 0);
var second = new CellAddress(0, 1);
var formula = new CellAddress(0, 2);
var date = new CellAddress(0, 3);
var heading = new CellAddress(2, 0);
var banner = new WorksheetMerge(Guid.NewGuid(), new(heading, new(2, 2)));
var conditional = new WorksheetConditionalFormat(Guid.NewGuid(), [new CellRange(formula, formula)],
    new CellValueCondition(WorksheetValidationOperator.Greater, 40), new ConditionalCellFormat(Fill: "#FFF1DD"));
var cells = ImmutableDictionary<CellAddress, Cell?>.Empty
    .Add(first, new Cell("12"))
    .Add(second, new Cell("30"))
    .Add(formula, new Cell("=SUM(Inputs)"))
    .Add(date, new Cell("=DATE(1904,2,29)", Style: new CellStyle(NumberFormat: CellNumberFormat.Date)))
    .Add(heading, new Cell("Quarter overview"));
var inputs = new WorkbookDefinedName(Guid.NewGuid(), "Inputs", sheet.Id, "=$A$1:$B$1");
var validation = new WorksheetValidation(Guid.NewGuid(), new CellRange(first, second), WorksheetValidationKind.Whole, First: 0, Second: 100);
var request = new ApplyRequest(session.DocumentId, snapshot.Revision,
    Guid.NewGuid(), "sdk-sample", [new SetWorkbookDateSystem(WorkbookDateSystem.Excel1904), new SetCells(sheet.Id, cells), new SetWorkbookName(inputs),
        new SetWorksheetValidation(sheet.Id, validation), new SetWorksheetMerge(sheet.Id, banner, Center: true),
        new SetWorksheetConditionalFormats(sheet.Id, [conditional]),
        new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1)]);
var edit = session.ApplyCommands(request);
if (session.ApplyCommands(request).Revision != edit.Revision)
    throw new InvalidDataException("Replaying the command changed the committed revision.");
var calculation = new CellAddress(1, formula.Column);
var outputRange = new CellRange(calculation, new CellAddress(1, date.Column));
var result = await session.CalculateAsync(sheet.Id, outputRange, edit.Revision, token);
Console.WriteLine($"{calculation} = {result.Cells[0].Display} (revision {result.Revision})");
if (result.Cells[0].Value.Number != 42 || result.Cells[1].Value.Number != 59 || result.Cells[1].Display != "1904-02-29")
    return 1;
if (result.Cells[0].DisplayStyle?.Fill != conditional.Format.Fill)
    throw new InvalidDataException("The value did not acquire its expected conditional fill.");
Console.WriteLine($"{outputRange.End} = {result.Cells[1].Display} (1904 date system, serial {result.Cells[1].Value.Number})");

var inputRange = new CellRange(new CellAddress(1, 0), new CellAddress(1, 1));
var outsideBounds = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(inputRange.Start, new Cell("250"));
try
{
    session.ApplyCommands(new(session.DocumentId, edit.Revision, Guid.NewGuid(), "sdk-sample", [new SetCells(sheet.Id, outsideBounds)]));
    throw new InvalidDataException("A value that violated the data validation rule was accepted.");
}
catch (WorksSdkException error) when (error.Diagnostic.Code == "CELL_VALIDATION_FAILED" && session.GetSnapshot().Revision == edit.Revision)
{
    Console.WriteLine($"Rejected an invalid edit at {error.Diagnostic.Location}.");
}

foreach (var format in new[] { DocumentFormat.Works, DocumentFormat.Xlsx })
{
    using var copy = new MemoryStream();
    await session.SaveCopyAsync(copy, format, cancellationToken: token);
    copy.Position = 0;
    await using var opened = await ExcelSdk.OpenAsync(copy, new WorksOpenOptions("calculation" + DocumentStore.Extension(format)), token);
    var workbook = ExcelSdk.GetDocument(opened);
    if (workbook.DefinedNames.Length != 1 || workbook.DefinedNames[0] != (inputs with { Formula = "=$A$2:$B$2" }))
        throw new InvalidDataException($"Reopening the {format} copy changed the named range.");
    if (workbook.Sheets[0].Validations.Length != 1 || workbook.Sheets[0].Validations[0] != (validation with { Range = inputRange }))
        throw new InvalidDataException($"Reopening the {format} copy changed the data validation rule.");
    var merged = workbook.Sheets[0].MergeAt(new CellAddress(3, 1));
    if (merged is null || merged.Id != banner.Id || merged.Range != new CellRange(new(3, 0), new(3, 2)))
        throw new InvalidDataException($"Reopening the {format} copy changed the merged heading.");
    var verified = await opened.CalculateAsync(workbook.Sheets[0].Id, outputRange, cancellationToken: token);
    if (workbook.Sheets[0].ConditionalFormats.Length != 1 || workbook.Sheets[0].ConditionalFormats[0].Id != conditional.Id ||
        verified.Cells[0].DisplayStyle?.Fill != conditional.Format.Fill)
        throw new InvalidDataException($"Reopening the {format} copy changed the conditional formatting.");
    if (workbook.DateSystem != WorkbookDateSystem.Excel1904 || verified.Cells[0].Value.Number != 42 ||
        verified.Cells[1].Value.Number != 59 || verified.Cells[1].Display != "1904-02-29")
        throw new InvalidDataException($"Reopening the {format} copy changed a calculated value or its date system.");
}

string pdfPath = Path.GetFullPath(args.FirstOrDefault() ?? "workbook.pdf");
PdfArtifact pdf;
await using (var output = new FileStream(pdfPath, FileMode.CreateNew, FileAccess.Write))
    pdf = await session.ExportAsync(output, "Calculation", edit.Revision, cancellationToken: token);
await using var openedPdf = await PdfSdk.OpenAsync(pdfPath, token);
var sourcePdf = PdfSdk.GetDocument(openedPdf);
var rotated = await PdfSdk.ComposePagesAsync([sourcePdf], [new PdfPagePlacement(0, 1, 1)],
    "Rotated proof", cancellationToken: token);
var hits = await DocumentOutput.FindPdfAsync(rotated.Document.Bytes, "42", token);
var dates = await DocumentOutput.FindPdfAsync(rotated.Document.Bytes, "1904-02-29", token);
var headings = await DocumentOutput.FindPdfAsync(rotated.Document.Bytes, "Quarter overview", token);
if (rotated.PageCount != 1 || hits.IsDefaultOrEmpty || dates.IsDefaultOrEmpty || headings.IsDefaultOrEmpty)
    throw new InvalidDataException("The composed PDF did not preserve the visible text.");
Console.WriteLine($"{pdf.PageCount} page(s) in {pdfPath}");
Console.WriteLine("Reopened JWORK and XLSX, and searched the rotated PDF.");
await PdfAnnotationExample.VerifyAsync(rotated.Document, null, token);
Console.WriteLine("Reopened and rendered the merged heading at A4:C4.");
Console.WriteLine("Applied and reopened the conditional fill at C2.");
var region = new LogicalBounds(35, 24, 380, 260);
var imageOptions = new PngPageOptions(PageNumber: 1, Dpi: 96, Clip: region, Background: PngBackground.Transparent,
    CalculationTime: DateTimeOffset.UnixEpoch);
using var firstPng = new MemoryStream();
using var secondPng = new MemoryStream();
var imagePlan = await session.PreflightPagePngAsync(imageOptions, edit.Revision, token);
var png = await session.RenderPagePngWithPreflightAsync(firstPng, imagePlan, token);
await session.RenderPagePngAsync(secondPng, imagePlan.Options, edit.Revision, token);
if (png != imagePlan.Image || png.Revision != edit.Revision || png.Region != region || png.PixelWidth != 507 || png.PixelHeight != 347 ||
    !firstPng.ToArray().AsSpan().SequenceEqual(secondPng.ToArray()))
    throw new InvalidDataException("The same workbook export produced different PNG data or geometry.");
Console.WriteLine("Rendered a reproducible PNG crop of the pinned workbook revision.");
await PngPreflightExample.VerifyAsync(token);
await TextNavigationExample.RunAsync(token);
await SlideTableExample.RunAsync(token);
await TextPictureExample.RunAsync(token);
await StructuredEditingExample.RunAsync(token);
await DocumentObjectsExample.RunAsync(token);
await ResourceLimitsExample.RunAsync(token);
await VerifyConditionalVisualsAsync(token);
await VerifyComplexTextAsync(token);
await VerifyWordOutlineAsync(token);
await SpreadsheetProtectionExample.VerifyAsync(token);
await StructuredFileExample.VerifyAsync(token);
await PdfFormExample.VerifyAsync(null, null, token);
await WordCommentsExample.VerifyAsync(token);
await WordRevisionsExample.VerifyAsync(token);
await WordEditingProtectionExample.VerifyPasswordRoundTripAsync(token);
await WordPageTypographyExample.VerifyEastAsianTypographyAsync(token);
await WordEmphasisExample.RunAsync(token);
await WordPhoneticGuideExample.RunAsync(token);
await WordSpeechExample.RunAsync(token);
await WordInkExample.RunAsync(token);
await MailRulesExample.RunAsync(token);
await MailMigrationExample.RunAsync(token);
await MailSmimeExample.RunAsync(token);
await CalendarSchedulingExample.RunAsync(token);
await CalendarOnlineMeetingExample.RunAsync(token);
await PowerPointCaptionExample.RunAsync(token);
await PowerPointVideoExample.RunAsync(token);
await PowerPointDiagramExample.RunAsync(token);
await ExcelRichValueExample.RunAsync(token);
await ExcelAdvancedChartExample.RunAsync(token);
await ExcelEmbeddedObjectExample.RunAsync(token);
await ExcelPersonalViewExample.RunAsync(token);
await PublisherExample.RunAsync(token);
await PublisherMigrationExample.RunAsync(token);
await PowerPointEffectExample.RunAsync(token);
await PdfPressExample.RunAsync(token);
await WordWatermarkExample.VerifyAsync(token);
await WordPageBandExample.VerifyAsync(token);
await WordNotesExample.VerifyAsync(token);
await WordDocumentFontsExample.RunAsync(null, token);
await WordDocumentHtmlExample.RunAsync(null, token);
await WordMailingExample.RunAsync(null, token);
await DocumentTemplateExample.VerifyAsync(token);
await FileSourceExample.VerifyAsync(token);
await CompatibilityReviewExample.VerifyAsync(token);
await LinkedChartWorkbookExample.VerifyAsync(token);
await WordLinkedChartExample.VerifyAsync(token);
await ChartClipboardExample.VerifyAsync(token);
await ShapeClipboardExample.VerifyAsync(token);
await ExcelChartExample.VerifyAsync(token);
await ExcelBubbleRadarExample.VerifyAsync(token);
await ExcelComboChartExample.VerifyAsync(token);
await ExcelChartTemplateExample.VerifyAsync(token);
await ExcelChartStackExample.VerifyAsync(token);
await ExcelChartPrintExample.VerifyAsync(token);
await ExcelScopedPrintExample.VerifyAsync(token);
await ExcelTextFormulasExample.VerifyAsync(token);
await ExcelSearchExample.VerifyAsync(token);
await ExcelSortPreflightExample.VerifyAsync(token);
await WorksheetMergedRowHeightExample.VerifyAsync(token);
await ExcelNotesExample.VerifyAsync(token);
await ExcelHeaderFooterExample.VerifyAsync(token);
await WorksheetSpillExample.VerifyAsync(token);
await ExcelLookupArraysExample.RunAsync(null, token);
await ExcelReferenceStyleExample.RunAsync(null, token);
await ExcelDefinedNameRenameExample.VerifyAsync(token);
await ExcelQuickFillExample.VerifyAsync(token);
await ExcelDisplayedPrecisionExample.RunAsync(null, token);
await ExcelXlsbExample.VerifyAsync(token);
await WorksheetLambdaExample.VerifyAsync(token);
await WorksheetFunctionExample.VerifyAsync(token);
await WorksheetCharactersExample.VerifyAsync(token);
await WorksheetDiagnosticsExample.VerifyAsync(token);
await WorksheetIntersectionExample.VerifyAsync(token);
await ExcelSolverExample.VerifyAsync(token);
await ExcelAnalysisExample.VerifyAsync(token);
await WorksheetPivotExample.VerifyAsync(token);
await WorksheetGoalSeekExample.VerifyAsync(token);
await WorksheetLegacyArrayExample.VerifyAsync(token);
await WorksheetSparklineExample.VerifyAsync(token);
await SlideTransitionExample.VerifyAsync(token);
await SlideInspectionExample.VerifyAsync(token);
await SlideCommentsExample.VerifyAsync(token);
await SlideAnimationExample.VerifyAsync(token);
await SlideChartExample.VerifyAsync(token);
await SlideRehearsalExample.VerifyAsync(token);
await SlideCustomShowsExample.VerifyAsync(token);
await SlideZoomExample.VerifyAsync(token);
await SlideMotionAnimationExample.VerifyAsync(token);
await SlideAnimationBuildExample.VerifyAsync(token);
await SlideAnimationTriggerExample.VerifyAsync(token);
await SlideAccessibilityExample.VerifyAsync(token);
await SlideMediaExample.VerifyAsync(token);
await SlideRichTextExample.VerifyAsync(token);
await SlideLayoutExample.VerifyAsync(token);
await SlideConnectorExample.VerifyAsync(token);
await SlideDesignLibraryExample.VerifyAsync(token);
await SlideSelectionExample.VerifyAsync(token);
await SlideMorphExample.VerifyAsync(token);
await SlideEquationExample.VerifyAsync(token);
await SlideVectorExample.VerifyAsync(token);
await PdfProtectionExample.VerifyAsync(null, token);
await PdfOcrLayerExample.VerifyAsync(token);
await PdfRedactionExample.VerifyAsync(token);
await PdfTextRecoveryExample.VerifyAsync(null, token);
await PdfSearchExample.VerifyAsync(null, token);
await VerticalPdfSearchExample.VerifyAsync(token);
await WordParagraphTabsExample.VerifyAsync(token);
await PdfContentEditExample.RunAsync(null, token);
await WordCaptionsExample.VerifyAsync(token);
await WordDirectoriesExample.VerifyAsync(token);
await WordSpanningFieldsExample.VerifyAsync(token);
await WordScopedContentsExample.VerifyAsync(token);
await WordBibliographyExample.VerifyAsync(token);
await WordVersionReviewExample.VerifyAsync(token);
await WordChaptersExample.VerifyAsync(token);
await WorksheetOutlineExample.VerifyAsync(token);
await FormulaAuditExample.VerifyAsync(token);
await FinancialFormulaExample.VerifyAsync(token);
await NativeDocumentMigrationExample.VerifyAsync(token);
await SavePreflightExample.VerifyAsync(token);
return 0;

static async Task VerifyWordOutlineAsync(CancellationToken token)
{
    var heading = TextParagraph.Create("Outline proof", ParagraphRole.Heading);
    await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [heading], new PageSetup()));
    var entry = (await WordSdk.GetOutlineAsync(word, cancellationToken: token)).Entries.Single();
    if (entry.Id != heading.Id || entry.ParagraphId != heading.Id || entry.PageNumber != 1 ||
        entry.PageLabel != 1 || entry.Offset != 0)
        throw new InvalidDataException("The Word outline lost its first heading or actual page.");
    using var output = new MemoryStream();
    await WordSdk.WriteWithTableOfContentsAsync(word, output, cancellationToken: token);
    output.Position = 0;
    await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("outline.docx"), token);
    var copy = WordSdk.GetDocument(reopened);
    if (copy.Paragraphs[0].Text != "目录" || copy.Paragraphs[2].Id != heading.Id ||
        copy.Paragraphs[1].Links.Single().Target != copy.Paragraphs[2].Bookmarks.Single().Name)
        throw new InvalidDataException("The DOCX contents did not point to the original heading.");
    Console.WriteLine("Reopened a linked DOCX table of contents and verified its original heading.");
    await WordSdk.InsertTableOfContentsAsync(word, cancellationToken: token);
    using var native = new MemoryStream();
    await word.SaveCopyAsync(native, DocumentFormat.Docx, cancellationToken: token);
    native.Position = 0;
    await using var dynamic = await WordSdk.OpenAsync(native, new WorksOpenOptions("fields.docx"), token);
    var field = WordSdk.GetFields(dynamic).Single(entry => entry.Field.Definition.Code.TrimStart().StartsWith("TOC ", StringComparison.Ordinal));
    if (!field.CachedResult.Contains(heading.Text, StringComparison.Ordinal) || field.Field.Definition.Dirty)
        throw new InvalidDataException("The native DOCX TOC field lost its computed result.");
    Console.WriteLine("Reopened a native DOCX TOC field with its calculated cache.");
}

static async Task VerifyConditionalVisualsAsync(CancellationToken token)
{
    var range = new CellRange(new(0, 0), new(2, 0));
    var sheet = Worksheet.Create("Balance") with
    {
        Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("-50"))
            .Add(new(1, 0), new("0")).Add(new(2, 0), new("150")),
        ConditionalFormats =
        [
            new(Guid.NewGuid(), [range],
                new DataBarCondition(new(WorksheetThresholdKind.Minimum), new(WorksheetThresholdKind.Maximum),
                    "#5FA1BB", MinimumLength: 0, MaximumLength: 100), new())
        ]
    };
    await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
    using var xlsx = new MemoryStream();
    await session.SaveCopyAsync(xlsx, DocumentFormat.Xlsx, cancellationToken: token);
    xlsx.Position = 0;
    await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("bars.xlsx"), token);
    var visible = await reopened.CalculateAsync(sheet.Id, range, cancellationToken: token);
    if (visible.Cells[0].DataBar is not { Start: 0, End: .25, Axis: .25 } ||
        visible.Cells[2].DataBar is not { Start: .25, End: 1, Axis: .25 })
        throw new InvalidDataException("The XLSX roundtrip changed the signed conditional data bars.");
    using var image = new MemoryStream();
    await reopened.RenderPagePngAsync(image, new PngPageOptions(Dpi: 72), cancellationToken: token);
    if (image.Length == 0) throw new InvalidDataException("The conditional workbook did not render.");
    Console.WriteLine("Reopened signed conditional data bars in XLSX and rendered the worksheet.");
}

static async Task VerifyComplexTextAsync(CancellationToken token)
{
    const string heading = "Plan سلام ١٢٣";
    var text = new TextDocument(Guid.NewGuid(), [TextParagraph.Create(heading)], new PageSetup());
    var artifact = await DocumentOutput.RenderPdfAsync(new DocumentSnapshot(0, text), "Complex script proof", token);
    using var pdf = UglyToad.PdfPig.PdfDocument.Open(artifact.Bytes, new UglyToad.PdfPig.ParsingOptions { UseActualText = true });
    var letters = pdf.GetPage(1).Letters;
    var first = letters.First(letter => letter.Value.Contains('س'));
    var last = letters.Last(letter => letter.Value.Contains('م'));
    if (first.StartBaseLine.X <= last.StartBaseLine.X ||
        (await DocumentOutput.FindPdfAsync(ImmutableArray.Create(artifact.Bytes), "سلام", token)).IsDefaultOrEmpty)
        throw new InvalidDataException("The fixed PDF lost the visual direction or logical Arabic text.");
    Console.WriteLine("Rendered right-to-left Arabic glyphs and retained searchable logical text.");
}
