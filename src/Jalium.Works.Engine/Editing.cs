using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public sealed record DocumentSnapshot(long Revision, OfficeDocument Document);

public sealed record EditCommand(
    Guid CommandId, Guid DocumentId, long BaseRevision, string Actor,
    DocumentEdit Edit, string Origin = "SDK", string? UndoGroup = null)
{
    public static EditCommand Create(DocumentSnapshot snapshot, DocumentEdit edit, string origin = "SDK", string? undoGroup = null)
        => new(Guid.NewGuid(), snapshot.Document.Id, snapshot.Revision, "local", edit, origin, undoGroup);
}

public sealed record EditResult(long Revision, bool Changed, ImmutableArray<Guid> Targets);

public sealed class EditConflictException(string message) : InvalidOperationException(message);

internal sealed class DocumentSessionClosedException() : InvalidOperationException("文档会话已关闭。");

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(EditBatch), "batch")]
[JsonDerivedType(typeof(ReplaceParagraphs), "replaceParagraphs")]
[JsonDerivedType(typeof(ReplaceTextParagraphSpan), "replaceTextParagraphSpan")]
[JsonDerivedType(typeof(InsertTextParagraphBoundary), "insertTextParagraphBoundary")]
[JsonDerivedType(typeof(DeleteTextParagraphBoundary), "deleteTextParagraphBoundary")]
[JsonDerivedType(typeof(ReplaceTextRanges), "replaceTextRanges")]
[JsonDerivedType(typeof(SetTextCommentBody), "setTextCommentBody")]
[JsonDerivedType(typeof(SetTextParagraphStyle), "setTextParagraphStyle")]
[JsonDerivedType(typeof(SetTextParagraphStyleAssignment), "setTextParagraphStyleAssignment")]
[JsonDerivedType(typeof(SetTextCharacterStyle), "setTextCharacterStyle")]
[JsonDerivedType(typeof(SetTextTheme), "setTextTheme")]
[JsonDerivedType(typeof(SetTextTableStyle), "setTextTableStyle")]
[JsonDerivedType(typeof(SetTextTableFloatingPosition), "setTextTableFloatingPosition")]
[JsonDerivedType(typeof(SetTextTableFormula), "setTextTableFormula")]
[JsonDerivedType(typeof(RefreshTextTableFormulas), "refreshTextTableFormulas")]
[JsonDerivedType(typeof(SetTextList), "setTextList")]
[JsonDerivedType(typeof(SetParagraphNavigation), "setParagraphNavigation")]
[JsonDerivedType(typeof(SetTextBookmark), "setTextBookmark")]
[JsonDerivedType(typeof(AddTextComment), "addTextComment")]
[JsonDerivedType(typeof(ReplyToTextComment), "replyToTextComment")]
[JsonDerivedType(typeof(SetTextCommentResolved), "setTextCommentResolved")]
[JsonDerivedType(typeof(ReanchorTextComment), "reanchorTextComment")]
[JsonDerivedType(typeof(SetTextFigure), "setTextFigure")]
[JsonDerivedType(typeof(RemoveTextFigure), "removeTextFigure")]
[JsonDerivedType(typeof(GroupTextFigures), "groupTextFigures")]
[JsonDerivedType(typeof(UngroupTextFigure), "ungroupTextFigure")]
[JsonDerivedType(typeof(AlignTextFigures), "alignTextFigures")]
[JsonDerivedType(typeof(SetTextChart), "setTextChart")]
[JsonDerivedType(typeof(SetTextProofingSettings), "setTextProofingSettings")]
[JsonDerivedType(typeof(SetParagraphProofing), "setParagraphProofing")]
[JsonDerivedType(typeof(SetParagraphPhoneticGuides), "setParagraphPhoneticGuides")]
[JsonDerivedType(typeof(ApplyTextProofingSuggestion), "applyTextProofingSuggestion")]
[JsonDerivedType(typeof(SetTextNote), "setTextNote")]
[JsonDerivedType(typeof(DeleteTextNote), "deleteTextNote")]
[JsonDerivedType(typeof(SetTextNoteSettings), "setTextNoteSettings")]
[JsonDerivedType(typeof(SetTextFontTable), "setTextFontTable")]
[JsonDerivedType(typeof(SetTextRevisionTracking), "setTextRevisionTracking")]
[JsonDerivedType(typeof(ReviseText), "reviseText")]
[JsonDerivedType(typeof(MoveTextWithRevision), "moveTextWithRevision")]
[JsonDerivedType(typeof(ReviewTextRevisions), "reviewTextRevisions")]
[JsonDerivedType(typeof(SetParagraphPicture), "setParagraphPicture")]
[JsonDerivedType(typeof(DeleteParagraphPicture), "deleteParagraphPicture")]
[JsonDerivedType(typeof(SetPagePicture), "setPagePicture")]
[JsonDerivedType(typeof(DeletePagePicture), "deletePagePicture")]
[JsonDerivedType(typeof(SetPageSetup), "setPageSetup")]
[JsonDerivedType(typeof(SetTextPageSetup), "setTextPageSetup")]
[JsonDerivedType(typeof(SetPageHeaderFooter), "setPageHeaderFooter")]
[JsonDerivedType(typeof(SetTextSectionBreak), "setTextSectionBreak")]
[JsonDerivedType(typeof(InsertTextSectionBreak), "insertTextSectionBreak")]
[JsonDerivedType(typeof(SetTextSectionColumns), "setTextSectionColumns")]
[JsonDerivedType(typeof(SetTextSectionTypography), "setTextSectionTypography")]
[JsonDerivedType(typeof(SetTextParagraphGrid), "setTextParagraphGrid")]
[JsonDerivedType(typeof(SetTextEastAsianTypography), "setTextEastAsianTypography")]
[JsonDerivedType(typeof(SetTextParagraphPagination), "setTextParagraphPagination")]
[JsonDerivedType(typeof(SetTextParagraphLayout), "setTextParagraphLayout")]
[JsonDerivedType(typeof(SetTextDefaultTabWidth), "setTextDefaultTabWidth")]
[JsonDerivedType(typeof(SetParagraphEquation), "setParagraphEquation")]
[JsonDerivedType(typeof(DeleteParagraphEquation), "deleteParagraphEquation")]
[JsonDerivedType(typeof(InsertDisplayEquation), "insertDisplayEquation")]
[JsonDerivedType(typeof(SetParagraphContentControl), "setParagraphContentControl")]
[JsonDerivedType(typeof(SetTextEditingProtection), "setTextEditingProtection")]
[JsonDerivedType(typeof(SetTextEditableRanges), "setTextEditableRanges")]
[JsonDerivedType(typeof(FillTextContentControl), "fillTextContentControl")]
[JsonDerivedType(typeof(DeleteParagraphContentControl), "deleteParagraphContentControl")]
[JsonDerivedType(typeof(SetTextCustomXmlItem), "setTextCustomXmlItem")]
[JsonDerivedType(typeof(RemoveTextSectionBreak), "removeTextSectionBreak")]
[JsonDerivedType(typeof(SetFirstPageNumber), "setFirstPageNumber")]
[JsonDerivedType(typeof(SetTextPageDecorations), "setTextPageDecorations")]
[JsonDerivedType(typeof(SetTextPageBackground), "setTextPageBackground")]
[JsonDerivedType(typeof(SetCells), "setCells")]
[JsonDerivedType(typeof(ImportWorksheetDelimitedText), "importWorksheetDelimitedText")]
[JsonDerivedType(typeof(SetWorkbookCells), "setWorkbookCells")]
[JsonDerivedType(typeof(SetWorkbookCellPalette), "setWorkbookCellPalette")]
[JsonDerivedType(typeof(SetWorksheetNamedStyle), "setWorksheetNamedStyle")]
[JsonDerivedType(typeof(SetWorkbookFontTheme), "setWorkbookFontTheme")]
[JsonDerivedType(typeof(SetWorksheetArrayFormula), "setWorksheetArrayFormula")]
[JsonDerivedType(typeof(SetWorksheetDataTable), "setWorksheetDataTable")]
[JsonDerivedType(typeof(DeleteWorksheetDataTable), "deleteWorksheetDataTable")]
[JsonDerivedType(typeof(SetWorksheetScenario), "setWorksheetScenario")]
[JsonDerivedType(typeof(DeleteWorksheetScenario), "deleteWorksheetScenario")]
[JsonDerivedType(typeof(ApplyWorksheetScenario), "applyWorksheetScenario")]
[JsonDerivedType(typeof(DeleteWorksheetArrayFormula), "deleteWorksheetArrayFormula")]
[JsonDerivedType(typeof(SetWorkbookLegacyIntersection), "setWorkbookLegacyIntersection")]
[JsonDerivedType(typeof(ChangeWorkbookExternalLinkTarget), "changeWorkbookExternalLinkTarget")]
[JsonDerivedType(typeof(RefreshWorkbookExternalLink), "refreshWorkbookExternalLink")]
[JsonDerivedType(typeof(BreakWorkbookExternalLink), "breakWorkbookExternalLink")]
[JsonDerivedType(typeof(ApplyWorkbookDataConnection), "applyWorkbookDataConnection")]
[JsonDerivedType(typeof(RemoveWorkbookDataConnection), "removeWorkbookDataConnection")]
[JsonDerivedType(typeof(AddWorksheet), "addWorksheet")]
[JsonDerivedType(typeof(RenameWorksheet), "renameWorksheet")]
[JsonDerivedType(typeof(MoveWorksheet), "moveWorksheet")]
[JsonDerivedType(typeof(CopyWorksheet), "copyWorksheet")]
[JsonDerivedType(typeof(SetWorksheetVisibility), "setWorksheetVisibility")]
[JsonDerivedType(typeof(SetWorksheetTabColor), "setWorksheetTabColor")]
[JsonDerivedType(typeof(DeleteWorksheet), "deleteWorksheet")]
[JsonDerivedType(typeof(FillRange), "fillRange")]
[JsonDerivedType(typeof(AutoFillWorksheetRange), "autoFillWorksheetRange")]
[JsonDerivedType(typeof(MoveWorksheetRange), "moveWorksheetRange")]
[JsonDerivedType(typeof(SortRows), "sortRows")]
[JsonDerivedType(typeof(SetFrozenPane), "setFrozenPane")]
[JsonDerivedType(typeof(SetWorksheetSplitView), "setWorksheetSplitView")]
[JsonDerivedType(typeof(SetWorkbookName), "setWorkbookName")]
[JsonDerivedType(typeof(RenameWorkbookName), "renameWorkbookName")]
[JsonDerivedType(typeof(DeleteWorkbookName), "deleteWorkbookName")]
[JsonDerivedType(typeof(InsertWorksheetAxis), "insertWorksheetAxis")]
[JsonDerivedType(typeof(DeleteWorksheetAxis), "deleteWorksheetAxis")]
[JsonDerivedType(typeof(MoveWorksheetAxis), "moveWorksheetAxis")]
[JsonDerivedType(typeof(SetWorksheetValidation), "setWorksheetValidation")]
[JsonDerivedType(typeof(DeleteWorksheetValidation), "deleteWorksheetValidation")]
[JsonDerivedType(typeof(SetWorkbookDateSystem), "setWorkbookDateSystem")]
[JsonDerivedType(typeof(SetWorkbookReferenceStyle), "setWorkbookReferenceStyle")]
[JsonDerivedType(typeof(SetWorkbookDisplayPrecision), "setWorkbookDisplayPrecision")]
[JsonDerivedType(typeof(SetWorkbookProtection), "setWorkbookProtection")]
[JsonDerivedType(typeof(SetWorksheetProtection), "setWorksheetProtection")]
[JsonDerivedType(typeof(SetWorksheetEditableRanges), "setWorksheetEditableRanges")]
[JsonDerivedType(typeof(SetWorksheetMerge), "setWorksheetMerge")]
[JsonDerivedType(typeof(DeleteWorksheetMerge), "deleteWorksheetMerge")]
[JsonDerivedType(typeof(SetWorksheetConditionalFormats), "setWorksheetConditionalFormats")]
[JsonDerivedType(typeof(CopyWorksheetConditionalFormats), "copyWorksheetConditionalFormats")]
[JsonDerivedType(typeof(SetWorksheetFilter), "setWorksheetFilter")]
[JsonDerivedType(typeof(SetWorkbookTableFilter), "setWorkbookTableFilter")]
[JsonDerivedType(typeof(ApplyWorksheetAdvancedFilter), "applyWorksheetAdvancedFilter")]
[JsonDerivedType(typeof(ClearWorksheetAdvancedFilter), "clearWorksheetAdvancedFilter")]
[JsonDerivedType(typeof(SetWorksheetOutline), "setWorksheetOutline")]
[JsonDerivedType(typeof(InsertWorksheetSubtotals), "insertWorksheetSubtotals")]
[JsonDerivedType(typeof(SetWorksheetPrintSettings), "setWorksheetPrintSettings")]
[JsonDerivedType(typeof(SetWorksheetChart), "setWorksheetChart")]
[JsonDerivedType(typeof(MoveWorksheetChart), "moveWorksheetChart")]
[JsonDerivedType(typeof(SetWorksheetDrawing), "setWorksheetDrawing")]
[JsonDerivedType(typeof(InsertWorksheetAdvancedChart), "insertWorksheetAdvancedChart")]
[JsonDerivedType(typeof(PlaceWorksheetAdvancedChart), "placeWorksheetAdvancedChart")]
[JsonDerivedType(typeof(SetWorksheetSparklineGroup), "setWorksheetSparklineGroup")]
[JsonDerivedType(typeof(DeleteWorksheetSparklines), "deleteWorksheetSparklines")]
[JsonDerivedType(typeof(SetWorksheetNote), "setWorksheetNote")]
[JsonDerivedType(typeof(SetWorksheetNotes), "setWorksheetNotes")]
[JsonDerivedType(typeof(SetWorksheetCommentThread), "setWorksheetCommentThread")]
[JsonDerivedType(typeof(SetWorkbookCommentTexts), "setWorkbookCommentTexts")]
[JsonDerivedType(typeof(SetWorksheetRowHeight), "setWorksheetRowHeight")]
[JsonDerivedType(typeof(RestoreWorksheetAutomaticRowHeight), "restoreWorksheetAutomaticRowHeight")]
[JsonDerivedType(typeof(SetWorksheetColumnWidth), "setWorksheetColumnWidth")]
[JsonDerivedType(typeof(SetWorksheetAxisSizes), "setWorksheetAxisSizes")]
[JsonDerivedType(typeof(SetWorksheetAxisVisibility), "setWorksheetAxisVisibility")]
[JsonDerivedType(typeof(SetWorkbookTable), "setWorkbookTable")]
[JsonDerivedType(typeof(SetWorksheetPivot), "setWorksheetPivot")]
[JsonDerivedType(typeof(SetWorkbookSlicer), "setWorkbookSlicer")]
[JsonDerivedType(typeof(SetWorkbookDataModel), "setWorkbookDataModel")]
[JsonDerivedType(typeof(RefreshWorkbookSlicer), "refreshWorkbookSlicer")]
[JsonDerivedType(typeof(RefreshWorksheetPivot), "refreshWorksheetPivot")]
[JsonDerivedType(typeof(SetWorksheetPivotDetails), "setWorksheetPivotDetails")]
[JsonDerivedType(typeof(DeleteWorksheetPivot), "deleteWorksheetPivot")]
[JsonDerivedType(typeof(ConvertWorkbookTableToRange), "convertWorkbookTableToRange")]
[JsonDerivedType(typeof(SetSlides), "setSlides")]
[JsonDerivedType(typeof(SetPresentationPageSize), "setPresentationPageSize")]
[JsonDerivedType(typeof(SetPresentationHandoutMaster), "setPresentationHandoutMaster")]
[JsonDerivedType(typeof(SetPresentationSections), "setPresentationSections")]
[JsonDerivedType(typeof(SetPresentationCustomShows), "setPresentationCustomShows")]
[JsonDerivedType(typeof(DuplicatePresentationSlide), "duplicatePresentationSlide")]
[JsonDerivedType(typeof(SetPresentationDesign), "setPresentationDesign")]
[JsonDerivedType(typeof(SetPresentationArtwork), "setPresentationArtwork")]
[JsonDerivedType(typeof(GroupSlideObjects), "groupSlideObjects")]
[JsonDerivedType(typeof(SetSlideObjectProperties), "setSlideObjectProperties")]
[JsonDerivedType(typeof(UngroupSlideObject), "ungroupSlideObject")]
[JsonDerivedType(typeof(SetPresentationSlideLayout), "setPresentationSlideLayout")]
[JsonDerivedType(typeof(SetPresentationView), "setPresentationView")]
[JsonDerivedType(typeof(SetSlideTable), "setSlideTable")]
[JsonDerivedType(typeof(SetSlideChart), "setSlideChart")]
[JsonDerivedType(typeof(SetSlideDiagram), "setSlideDiagram")]
[JsonDerivedType(typeof(SetSlideRehearsal), "setSlideRehearsal")]
[JsonDerivedType(typeof(CleanPresentation), "cleanPresentation")]
[JsonDerivedType(typeof(AddSlideComment), "addSlideComment")]
[JsonDerivedType(typeof(ReplyToSlideComment), "replyToSlideComment")]
[JsonDerivedType(typeof(SetSlideCommentResolved), "setSlideCommentResolved")]
[JsonDerivedType(typeof(DeleteSlideComment), "deleteSlideComment")]
[JsonDerivedType(typeof(SetSlideAnimations), "setSlideAnimations")]
public abstract record DocumentEdit
{
    internal abstract OfficeDocument Apply(OfficeDocument document);
    public abstract ImmutableArray<Guid> Targets { get; }

    internal OfficeDocument ApplyChecked(OfficeDocument document)
    {
        // Sorting retains its checked region for the explicit cell changes.
        if (document is WorkbookDocument workbook && this is not SortRows) WorksheetProtectionPolicy.CheckCommand(workbook, this);
        if (document is TextDocument text) TextEditingProtectionPolicy.CheckCommand(text, this);
        if (document is PresentationDocument { IsEditRestricted: true })
            throw new UnauthorizedAccessException("演示文稿已限制编辑。");
        var result = Apply(document);
        if (this is TextSectionFormatEdit formatting && document is TextDocument original && result is TextDocument formatted)
            result = TextSectionFormatRevisions.Track(original, formatted, formatting);
        if (document is TextDocument prior && result is TextDocument projected &&
            this is not (EditBatch or InsertTextParagraphBoundary or DeleteTextParagraphBoundary or InsertTextSectionBreak or RemoveTextSectionBreak or
                ReplaceParagraphs { FieldSpans.IsDefault: false }) &&
            !(this is ReviewTextRevisions && TextParagraphBoundaries.Present(prior)) && projected.FieldSpans == prior.FieldSpans)
            result = TextFieldSpans.Remap(prior, projected);
        if (document is TextDocument previous && result is TextDocument current &&
            this is not (EditBatch or ApplyTextProofingSuggestion or ReplaceTextRanges))
        {
            if (this is not SetTextList) current = TextParagraphNumbering.Refresh(previous, current);
            if (current.Figures == previous.Figures && TextFigures.Reanchor(previous, current.Paragraphs) is { } figures && figures != current.Figures)
                current = current with { Figures = figures };
            if (this is not (SetTextBookmark or SetParagraphNavigation or RefreshTextTableFormulas or ReviseText or
                MoveTextWithRevision or ReviewTextRevisions or SetParagraphEquation or DeleteParagraphEquation or
                SetParagraphContentControl or DeleteParagraphContentControl or ReplaceTextParagraphSpan or InsertTextParagraphBoundary or
                DeleteTextParagraphBoundary or InsertTextSectionBreak or RemoveTextSectionBreak or ReplaceParagraphs { UseSuppliedNavigation: true }))
                current = TextNavigation.RemapBookmarks(previous, current);
            if (this is not (SetTextBookmark or SetParagraphNavigation))
            {
                var replacement = this as ReplaceParagraphs;
                current = TextNavigation.RemapTableBookmarks(previous, current, replacement?.TableColumnChange,
                    navigationSupplied: replacement?.UseSuppliedNavigation == true);
            }
            if (current.Paragraphs != previous.Paragraphs || current.Tables != previous.Tables)
                TextNavigation.ValidateBookmarkEnds(current);
            TextStructureRevisions.CheckEdit(previous, current);
            return TextEditingProtectionPolicy.AfterEdit(previous, current, this);
        }
        if (document is not WorkbookDocument before || result is not WorkbookDocument after) return result;
        WorkbookWorksheetChanges.CarryForward(before, after);
        if (this is ApplyWorkbookCalculation) return after;
        if (this is not (EditBatch or SetCells or SetWorkbookCells))
            after = WorkbookDisplayPrecision.RoundChangedConstants(before, after);
        if (this is DeleteWorksheet or RenameWorksheet or SetWorkbookName or RenameWorkbookName or DeleteWorkbookName or InsertWorksheetAxis or
            DeleteWorksheetAxis or MoveWorksheetAxis or SetWorkbookTable or ConvertWorkbookTableToRange)
            after = WorkbookCharts.PreserveLostSources(before, after);
        after = WorkbookSlicers.AfterCommand(before, after, this);
        after = WorkbookPivotCharts.AfterCommand(before, after);
        after = WorkbookCoordinateHistory.AfterCommand(before, after, this);
        if (this is not (EditBatch or SetCells or SetWorkbookCells))
            WorkbookDataTables.ValidateEdit(before, after);
        WorkbookWorksheetChanges.CarryForward((WorkbookDocument)result, after);
        if (this is DeleteWorksheet && !ReferenceEquals(result, after))
            WorkbookCellEdits.CarryForward((WorkbookDocument)result, after);
        return this is EditBatch ? after : WorkbookCalculationEdits.AfterEdit(before, after);
    }
}

public sealed record EditBatch(ImmutableArray<DocumentEdit> Edits) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Edits.SelectMany(edit => edit.Targets).Distinct().ToImmutableArray();

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        foreach (var edit in Edits)
            document = edit.ApplyChecked(document);
        return document;
    }
}

public sealed record ReplaceParagraphs(ImmutableArray<TextParagraph> Paragraphs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<TextTable> Tables = default,
    bool UseSuppliedPictures = false, bool UseSuppliedFields = false, bool UseSuppliedNavigation = false,
    string? RevisionAuthor = null, DateTimeOffset? RevisionTime = null) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<RasterAsset> AddAssets { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<TextFieldSpan> FieldSpans { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTableColumnChange? TableColumnChange { get; init; }

    public override ImmutableArray<Guid> Targets => Paragraphs.Select(paragraph => paragraph.Id).ToImmutableArray();

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持段落编辑。");
        var paragraphs = TextNavigation.Preserve(text.Paragraphs, Paragraphs, UseSuppliedPictures, UseSuppliedFields, UseSuppliedNavigation);
        var tables = TextTableFloatingPosition.AlignAnchors(Tables.IsDefault ? Reanchor(text, paragraphs) : Tables, paragraphs);
        var assets = text.Assets;
        if (!AddAssets.IsDefaultOrEmpty)
        {
            foreach (var asset in AddAssets) asset.Validate();
            assets = assets.SetItems(AddAssets.Select(asset => KeyValuePair.Create(asset.Id, asset)));
        }
        var spans = FieldSpans.IsDefault ? text.FieldSpans : FieldSpans;
        DocumentValidation.TextBody(paragraphs, tables, assets, text.PagePictures, spans);
        TextStyleResolver.ValidateAssignments(text.Styles, paragraphs, tables);
        TextTableStyleResolver.ValidateAssignments(text.TableStyles, tables);
        TextContentControls.CheckLocks(text, paragraphs, tables);
        TextNumbering.Validate(text with { Paragraphs = paragraphs, Tables = tables });
        if (text.Paragraphs.SequenceEqual(paragraphs) && text.Tables.SequenceEqual(tables) && text.FieldSpans.SequenceEqual(spans))
            return text;
        var updated = TextNotes.Remap(text, TextComments.Remap(text, TextPictures.Prune(TextSections.AfterBodyEdit(text, paragraphs) with
        {
            Tables = tables, Assets = assets, FieldSpans = spans
        })));
        if (!FieldSpans.IsDefault) TextFieldSpans.Validate(updated);
        if (!AddAssets.IsDefaultOrEmpty) DocumentValidation.AssetBudget(updated.Assets);
        return TextRevisions.AfterProjection(text, updated, RevisionAuthor, RevisionTime);

        static ImmutableArray<TextTable> Reanchor(TextDocument document, ImmutableArray<TextParagraph> paragraphs)
        {
            if (document.Tables.IsEmpty || paragraphs.IsDefaultOrEmpty)
                return document.Tables;
            var ids = paragraphs.Select(p => p.Id).ToHashSet();
            return document.Tables.Select(table => table.ParentCellId is null && table.AfterParagraphId is { } anchor && !ids.Contains(anchor)
                ? table with { AfterParagraphId = paragraphs[0].Id } : table).ToImmutableArray();
        }
    }
}

public sealed record SetPageSetup(PageSetup Page) : TextSectionFormatEdit
{
    internal override Guid? SectionAnchor => null;
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document) => new SetTextPageSetup(Page).Apply(document);
}

/// <summary>Updates one section's page setup and optionally the binding mode for the document.</summary>
public sealed record SetTextPageSetup(PageSetup? Page, Guid? AfterParagraphId = null, TextPageBinding? Binding = null) : TextSectionFormatEdit
{
    internal override Guid? SectionAnchor => AfterParagraphId;
    public override ImmutableArray<Guid> Targets => AfterParagraphId is { } id ? [id] : [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text)
            throw new InvalidOperationException("当前文档不支持此页面设置。");
        var binding = Binding ?? text.PageBinding;
        TextDocument updated;
        if (AfterParagraphId is { } id)
        {
            var section = text.SectionBreaks.FirstOrDefault(section => section.AfterParagraphId == id)
                ?? throw new InvalidDataException("所选分节已被移除。");
            if (section.Page == Page && text.PageBinding == binding) return text;
            updated = text with { SectionBreaks = text.SectionBreaks.Replace(section, section with { Page = Page }), PageBinding = binding };
        }
        else
        {
            if (Page is null) throw new InvalidDataException("缺少首节的页面设置。");
            if (text.Page == Page && text.PageBinding == binding) return text;
            updated = text with { Page = Page, PageBinding = binding };
        }
        TextSections.Validate(updated);
        return updated;
    }
}

public sealed record SetCells(Guid SheetId, ImmutableDictionary<CellAddress, Cell?> Values) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? ApplyTo(workbook) : throw new InvalidOperationException("当前文档不是工作簿。");

    internal WorkbookDocument ApplyTo(WorkbookDocument workbook, ICollection<WorksheetValidationIssue>? validationPreview = null)
        => ApplyAll(workbook, [this], validationPreview);

    internal WorkbookDocument ApplySortTo(WorkbookDocument workbook, WorksheetProtectionPolicy.SortWriteRegion? sortWriteRegion)
        => ApplyAll(workbook, [this], null, sortWriteRegion);

    internal static WorkbookDocument ApplyAll(WorkbookDocument workbook, ImmutableArray<SetCells> edits,
        ICollection<WorksheetValidationIssue>? validationPreview = null)
        => ApplyAll(workbook, edits, validationPreview, null);

    private static WorkbookDocument ApplyAll(WorkbookDocument workbook, ImmutableArray<SetCells> edits,
        ICollection<WorksheetValidationIssue>? validationPreview, WorksheetProtectionPolicy.SortWriteRegion? sortWriteRegion)
    {
        if (edits.IsDefault || edits.Length > workbook.Sheets.Length || edits.Any(edit => edit?.Values is null) ||
            edits.Select(edit => edit.SheetId).Distinct().Count() != edits.Length)
            throw new ArgumentException("每张工作表只能包含一组有效的单元格编辑。", nameof(edits));
        var sheets = workbook.Sheets.ToBuilder();
        var staged = new List<StagedCells>(edits.Length);
        bool checkRichValues = false;
        foreach (var edit in edits)
        {
            int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == edit.SheetId);
            var sheet = workbook.Sheets[index];
            var cells = sheet.Cells.ToBuilder();
            var changes = sheet.Protection is not null || workbook.PrecisionAsDisplayed
                ? ImmutableDictionary.CreateBuilder<CellAddress, Cell?>() : null;
            foreach (var (address, cell) in edit.Values)
            {
                DocumentValidation.Cell(address, cell);
                var original = sheet.Cells.GetValueOrDefault(address);
                checkRichValues |= cell?.RichValue is not null && original?.RichValue != cell.RichValue;
                var prepared = WorksheetNamedStyles.PrepareCell(workbook, original, cell);
                var replacement = WorksheetProtectionPolicy.CheckCellChange(sheet, address, prepared, sortWriteRegion);
                if (workbook.PrecisionAsDisplayed)
                {
                    replacement = WorkbookDisplayPrecision.RoundConstant(sheet, address, replacement);
                    if (workbook.CalculationMode == WorkbookCalculationMode.Manual &&
                        replacement is { IsFormula: true } formula && original?.Style != formula.Style)
                        replacement = WorkbookDisplayPrecision.RoundSavedCell(sheet, address, formula);
                }
                if (changes is not null) changes[address] = replacement;
                if (replacement is null) cells.Remove(address);
                else cells[address] = replacement;
            }
            if (cells.Count > DocumentValidation.MaximumCells)
                throw new InvalidDataException("工作表超出单元格预算。");
            var effective = changes?.ToImmutable() ?? edit.Values;
            WorkbookLegacyArrays.CheckEdits(sheet, effective);
            WorkbookDataTables.CheckEdits(sheet, effective);
            WorkbookPivots.CheckEdits(sheet, effective);
            WorkbookCalculation.CheckSpillEdits(workbook, edit.SheetId, effective);
            var updated = cells.ToImmutable();
            if (ReferenceEquals(updated, sheet.Cells)) continue;
            WorksheetMerges.CheckEdits(sheet, effective);
            var automatic = sheet.AutomaticRowHeights?.RemoveRange(effective.Keys.Select(address => address.Row));
            sheets[index] = sheet with { Cells = updated, AutomaticRowHeights = automatic is { Count: > 0 } ? automatic : null };
            staged.Add(new(index, effective));
        }
        if (staged.Count == 0) return workbook;

        var candidate = workbook with { Sheets = sheets.MoveToImmutable() };
        bool generatedChanges = false;
        for (int index = 0; index < staged.Count; index++)
        {
            var stage = staged[index];
            candidate = WorkbookTables.OnCellChanges(workbook, candidate, stage.Index, stage.Changes, out var generated);
            WorksheetProtectionPolicy.CheckGeneratedChanges(workbook.Sheets[stage.Index], candidate.Sheets[stage.Index], generated);
            if (generated is null) continue;
            generatedChanges = true;
            staged[index] = stage with { Changes = stage.Changes.SetItems(generated) };
        }
        if (checkRichValues) WorksheetRichValueBudget.Check(candidate.Sheets);
        // Each rule observes the completed edit, including values written on other sheets.
        WorkbookCalculation? validation = null;
        foreach (var stage in staged)
            WorksheetValidationRules.CheckEdits(candidate, workbook.Sheets[stage.Index], stage.Changes, validationPreview, ref validation);
        if (!generatedChanges && staged.Count == 1)
            WorkbookCellEdits.Record(workbook, candidate, workbook.Sheets[staged[0].Index].Id, staged[0].Changes);
        else
            WorkbookCellEdits.KeepStructuralBase(workbook, candidate);
        return candidate;
    }

    private readonly record struct StagedCells(int Index, ImmutableDictionary<CellAddress, Cell?> Changes);
}

/// <summary>Applies cell changes across sheets in one transaction before evaluating any validation rules.</summary>
public sealed record SetWorkbookCells(ImmutableArray<SetCells> Sheets) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [.. Sheets.Select(sheet => sheet.SheetId)];
    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? SetCells.ApplyAll(workbook, Sheets) : throw new InvalidOperationException("当前文档不是工作簿。");
}

public sealed record AddWorksheet(Worksheet Sheet) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [Sheet.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        var updated = workbook with { Sheets = workbook.Sheets.Add(Sheet) };
        DocumentValidation.Sheets(updated.Sheets);
        WorkbookCellEdits.KeepStructuralBase(workbook, updated);
        return updated;
    }
}

public sealed record SetSlides(ImmutableArray<Slide> Slides,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<RasterAsset> AddAssets = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<SlideMediaAsset> AddMediaAssets = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<SlideVisualAsset> AddVisualAssets = default) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Slides.Select(slide => slide.Id).ToImmutableArray();

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument presentation)
            throw new InvalidOperationException("当前文档不是演示文稿。");
        if (!AddAssets.IsDefaultOrEmpty)
            foreach (var asset in AddAssets)
                asset.Validate();
        var assets = AddAssets.IsDefaultOrEmpty ? presentation.Assets
            : presentation.Assets.SetItems(AddAssets.Select(asset => KeyValuePair.Create(asset.Id, asset)));
        var mediaAssets = AddMediaAssets.IsDefaultOrEmpty ? presentation.MediaAssets
            : presentation.MediaAssets.SetItems(AddMediaAssets.Select(asset => KeyValuePair.Create(asset.Id, asset)));
        var visualAssets = AddVisualAssets.IsDefaultOrEmpty ? presentation.VisualAssets
            : presentation.VisualAssets.SetItems(AddVisualAssets.Select(asset => KeyValuePair.Create(asset.Id, asset)));
        var slides = SlideAnimationTargets.Reconcile(SlideAction.RemoveDeletedTargets(Slides, presentation.Slides), presentation.Slides);
        slides = SlideRehearsal.Reconcile(slides, presentation.Slides);
        if (presentation.Design is { } design)
        {
            var oldSlides = presentation.Slides.ToDictionary(slide => slide.Id);
            slides = slides.Select(slide => oldSlides.TryGetValue(slide.Id, out var previous)
                ? SlideDesignProjection.TrackLocalEdits(slide, previous) : slide).ToImmutableArray();
            var projection = new SlideDesignProjection(design);
            projection.ValidateSlides(slides);
            SlideDesignProjection.ValidateArtworkResources(design, assets, visualAssets);
            slides = projection.Resolve(slides, presentation.Width);
        }
        else SlideDesignProjection.ValidateWithoutDesign(slides);
        slides = SlideConnectorGeometry.Reconcile(slides, presentation.Slides);
        DocumentValidation.Slides(slides, assets, mediaAssets, visualAssets);
        var objects = presentation.SourceObjects(slides, presentation.Design);
        var references = SlidePictureAssets.References(objects, presentation.Design).ToHashSet();
        assets = assets.RemoveRange(assets.Keys.Where(id => !references.Contains(id)));
        var mediaReferences = objects.Select(shape => shape.Media?.EmbeddedAssetId).OfType<Guid>().ToHashSet();
        mediaAssets = mediaAssets.RemoveRange(mediaAssets.Keys.Where(id => !mediaReferences.Contains(id)));
        var visualReferences = objects.Select(shape => shape.Visual?.AssetId).OfType<Guid>().ToHashSet();
        visualAssets = visualAssets.RemoveRange(visualAssets.Keys.Where(id => !visualReferences.Contains(id)));
        DocumentValidation.AssetBudget(assets);
        if (!ReferenceEquals(mediaAssets, presentation.MediaAssets)) SlideMediaAsset.ValidateAssets(mediaAssets);
        if (!ReferenceEquals(visualAssets, presentation.VisualAssets)) SlideVisualAsset.ValidateAssets(visualAssets);
        return presentation.Slides.SequenceEqual(slides) && ReferenceEquals(assets, presentation.Assets) &&
            ReferenceEquals(mediaAssets, presentation.MediaAssets) && ReferenceEquals(visualAssets, presentation.VisualAssets)
            ? presentation : PresentationZooms.AfterStructureEdit(presentation, PresentationCustomShows.AfterSlideEdits(presentation with
            {
                Slides = slides, Assets = assets, MediaAssets = mediaAssets, VisualAssets = visualAssets,
                Sections = PresentationSections.Rebase(presentation, slides)
            }, presentation.Slides));
    }
}

public sealed partial class DocumentSession
{
    private const int HistoryLimit = 100;
    private const int IdempotencyLimit = 4096;
    private readonly object _gate = new();
    private readonly List<HistoryEntry> _undo = [];
    private readonly List<HistoryEntry> _redo = [];
    private readonly Dictionary<Guid, (EditCommand Command, EditResult Result)> _processed = [];
    private readonly Queue<Guid> _processedOrder = [];
    private DocumentSnapshot _snapshot;
    private OfficeDocument? _savedDocument;
    private string? _path;
    private SourceFile? _source;
    private OfficePackageEncryption? _protection;
    private string? _displayName;
    private string? _lastUndoGroup;
    private WorksheetTabSelection? _worksheetTabs;
    private ImmutableDictionary<Guid, WorksheetSplitView> _splitViewOverrides = ImmutableDictionary<Guid, WorksheetSplitView>.Empty;
    private bool _editingEnded;

    internal SemaphoreSlim SaveGate { get; } = new(1, 1);
    internal Guid SaveSessionId { get; } = Guid.NewGuid();
    public bool IsReadOnly { get; }
    public bool IsRecovered { get; }
    public ImmutableArray<CompatibilityNotice> Notices { get; }

    public event EventHandler<DocumentSnapshot>? Changed;
    internal event EventHandler<WorksheetTabSelection>? WorksheetTabsChanged;

    internal DocumentSession(OfficeDocument document, string? path = null, SourceFile? source = null,
        ImmutableArray<CompatibilityNotice> notices = default, bool readOnly = false, long revision = 0,
        bool recovered = false, string? displayName = null, CancellationToken cancellationToken = default,
        OfficePackageEncryption? protection = null)
    {
        DocumentValidation.Validate(document);
        if (source is null && document is WorkbookDocument { PrecisionAsDisplayed: true } precisionWorkbook)
            document = WorkbookDisplayPrecision.RoundChangedConstants(precisionWorkbook with { PrecisionAsDisplayed = false }, precisionWorkbook);
        if (document is PresentationDocument { Design: { } design } presentation)
        {
            var slides = new SlideDesignProjection(design).Resolve(presentation.Slides, presentation.Width);
            if (slides != presentation.Slides)
            {
                document = presentation with { Slides = slides };
                if (source is not null) source = source with { Original = document };
            }
        }
        if (document is TextDocument text)
        {
            var numbered = TextParagraphNumbering.Refresh(null, text, cancellationToken: cancellationToken);
            var refreshed = source?.Format.IsWordPackage() == true ? TextTableFormulaCalculation.Refresh(numbered, cancellationToken) : numbered;
            document = TextHeadingReferences.Refresh(refreshed, cancellationToken);
            if (source is not null && !ReferenceEquals(text, document)) source = source with { Original = document };
        }
        _snapshot = new DocumentSnapshot(revision, document);
        if (document is WorkbookDocument workbook) _worksheetTabs = WorksheetTabs.Normalize(workbook, workbook.TabSelection);
        _savedDocument = (path is null && source is null) || recovered ? null : document;
        _path = path;
        _source = source is not null && document is PresentationDocument && !notices.IsDefaultOrEmpty &&
            notices.Any(n => n.Code is "OOXML-SIGNATURE" or "ODP-SIGNATURE")
            ? source with { HasPresentationSignature = true } : source;
        _protection = protection;
        _displayName = displayName;
        IsReadOnly = readOnly || document is PresentationDocument { IsEditRestricted: true };
        IsRecovered = recovered;
        Notices = notices.IsDefault ? [] : notices;
    }

    public static DocumentSession Create(DocumentKind kind) => new(DocumentFactory.Create(kind));
    public static DocumentSession FromDocument(OfficeDocument document) => new(document);

    public DocumentSnapshot Snapshot { get { lock (_gate) return _snapshot; } }
    public bool IsDirty { get { lock (_gate) return !ReferenceEquals(_savedDocument, _snapshot.Document); } }
    public bool IsPasswordProtected { get { lock (_gate) return _protection is not null; } }
    public string? Path { get { lock (_gate) return _path; } }
    public DocumentFormat? SourceFormat { get { lock (_gate) return _source?.Format; } }
    public string? DisplayName { get { lock (_gate) return _displayName; } }
    public DocumentSourceInfo SourceInfo
    {
        get
        {
            lock (_gate)
                return new(_path is null ? _source?.InputName : System.IO.Path.GetFileName(_path),
                    _path, _source?.Format, IsReadOnly);
        }
    }
    public bool CanUndo { get { lock (_gate) return !_editingEnded && _undo.Count != 0 && !IsReadOnly; } }
    public bool CanRedo { get { lock (_gate) return !_editingEnded && _redo.Count != 0 && !IsReadOnly; } }

    internal WorksheetTabSelection GetWorksheetTabs(Guid? windowId = null)
    {
        lock (_gate)
            return windowId is { } id ? FindWorkbookWindow(id).Tabs :
                _worksheetTabs ?? throw new InvalidOperationException("当前文档不是工作簿。");
    }

    internal WorksheetSplitView? GetWorksheetSplitView(Guid sheetId)
    {
        lock (_gate)
        {
            var book = WorksheetManagement.Workbook(_snapshot.Document);
            var sheet = book.Sheets[WorksheetManagement.Index(book, sheetId)];
            return _splitViewOverrides.GetValueOrDefault(sheetId) ?? sheet.SplitView;
        }
    }

    internal void UpdateWorksheetSplitViewport(Guid sheetId, WorksheetSplitView view, Guid? windowId = null)
    {
        lock (_gate)
        {
            EnsureActive();
            var book = WorksheetManagement.Workbook(_snapshot.Document);
            var sheet = book.Sheets[WorksheetManagement.Index(book, sheetId)];
            if (windowId is { } id)
            {
                var window = FindWorkbookWindow(id);
                if (window.Worksheets.GetValueOrDefault(sheetId) is not { SplitView: { } current } state ||
                    current.ColumnSplitTwips != view.ColumnSplitTwips || current.RowSplitTwips != view.RowSplitTwips || !view.IsValid)
                    throw new ArgumentException("当前工作表的拆分位置或窗格选区已变化。", nameof(view));
                if (!WorksheetSplitView.Equal(current, view))
                    ChangeWorkbookWindow(book, window with { Worksheets = window.Worksheets.SetItem(sheetId, state with { SplitView = view }) });
                return;
            }
            if (sheet.SplitView is not { } layout || layout.ColumnSplitTwips != view.ColumnSplitTwips ||
                layout.RowSplitTwips != view.RowSplitTwips || !view.IsValid)
                throw new ArgumentException("当前工作表的拆分位置或窗格选区已变化。", nameof(view));
            if (WorksheetSplitView.Equal(layout, view))
                _splitViewOverrides = _splitViewOverrides.Remove(sheetId);
            else if (!WorksheetSplitView.Equal(_splitViewOverrides.GetValueOrDefault(sheetId), view))
                _splitViewOverrides = _splitViewOverrides.SetItem(sheetId, view);
        }
    }

    internal WorksheetTabSelection SelectWorksheetTabs(Guid activeSheetId, ImmutableArray<Guid> selectedSheetIds, Guid? windowId = null)
    {
        WorksheetTabSelection view;
        lock (_gate)
        {
            EnsureActive();
            var book = WorksheetManagement.Workbook(_snapshot.Document);
            var sheets = WorksheetTabs.SelectedSheets(book, selectedSheetIds);
            if (!sheets.Any(sheet => sheet.Id == activeSheetId))
                throw new ArgumentException("当前工作表必须在所选工作表内。", nameof(activeSheetId));
            view = new(activeSheetId, [.. sheets.Select(sheet => sheet.Id)]);
            if (windowId is { } id)
            {
                var window = FindWorkbookWindow(id);
                if (WorksheetTabs.Equal(window.Tabs, view)) return window.Tabs;
                ChangeWorkbookWindow(book, window with { Tabs = view });
            }
            else
            {
                if (WorksheetTabs.Equal(_worksheetTabs, view)) return _worksheetTabs!;
                _worksheetTabs = view;
            }
        }
        if (windowId is { } changedId) WorkbookWindowChanged?.Invoke(this, changedId);
        else WorksheetTabsChanged?.Invoke(this, view);
        return view;
    }

    public EditResult Execute(EditCommand command)
    {
        DocumentSnapshot updated;
        EditResult result;
        lock (_gate)
        {
            EnsureWritable();
            if (command.DocumentId != _snapshot.Document.Id || string.IsNullOrWhiteSpace(command.Actor) || command.CommandId == Guid.Empty)
                throw new ArgumentException("编辑命令缺少文档、操作者或命令标识。", nameof(command));
            if (_processed.TryGetValue(command.CommandId, out var previous))
            {
                if (previous.Command != command)
                    throw new EditConflictException("同一命令标识不可用于不同操作。");
                return previous.Result;
            }
            if (_workbookMoves?.ContainsKey(command.CommandId) == true)
                throw new EditConflictException("同一命令标识不可用于不同操作。");
            if (command.BaseRevision != _snapshot.Revision)
                throw new EditConflictException("文档版本已变化，请基于当前版本重试。");

            var before = _snapshot.Document;
            var after = PrepareEdit(_snapshot, command.Edit);
            bool changed = !ReferenceEquals(before, after);
            var targets = changed ? command.Edit.Targets : [];
            if (changed)
            {
                string? group = command.UndoGroup is { Length: > 0 } name ? command.Actor + "\0" + name : null;
                if (WorksheetProtectionPolicy.Changed(before, after, command.Edit) ||
                    TextEditingProtectionPolicy.Changed(before, after, command.Edit))
                {
                    _undo.Clear();
                    group = null;
                }
                else if (group is not null && group == _lastUndoGroup && _undo.Count != 0 && _redo.Count == 0 &&
                    _undo[^1].Actor == command.Actor)
                    _undo[^1] = _undo[^1] with { After = after, OnlyCells = _undo[^1].OnlyCells && OnlyWorkbookCells(command.Edit) };
                else
                {
                    _undo.Add(new HistoryEntry(before, after, _splitViewOverrides, Actor: command.Actor,
                        OnlyCells: before is WorkbookDocument && OnlyWorkbookCells(command.Edit)));
                    if (_undo.Count > HistoryLimit)
                        _undo.RemoveAt(0);
                }
                _lastUndoGroup = group;
                _redo.Clear();
                ReconcileWorksheetViews(before, after);
                _snapshot = new DocumentSnapshot(_snapshot.Revision + 1, after);
            }
            updated = _snapshot;
            result = new EditResult(updated.Revision, changed, targets);
            _processed[command.CommandId] = (command, result);
            RememberCommand(command.CommandId);
        }
        if (result.Changed)
            NotifyChange(updated, command.Origin, result.Targets);
        return result;
    }

    internal static OfficeDocument PrepareEdit(DocumentSnapshot snapshot, DocumentEdit edit, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        TextProofing.ValidateRevision(snapshot, edit);
        var before = snapshot.Document;
        var after = edit.ApplyChecked(before);
        if (edit is not RefreshTextTableFormulas && before is TextDocument oldText && after is TextDocument newText &&
            (oldText.Tables != newText.Tables || oldText.Paragraphs != newText.Paragraphs || oldText.Proofing != newText.Proofing ||
                oldText.EditingProtection != newText.EditingProtection || oldText.Revisions != newText.Revisions))
            after = TextTableFormulaCalculation.Refresh(newText, token);
        if (before is TextDocument priorText && after is TextDocument nextText &&
            (priorText.Paragraphs != nextText.Paragraphs || priorText.Tables != nextText.Tables ||
                priorText.Lists != nextText.Lists || priorText.ListStyles != nextText.ListStyles || priorText.NumberingStyles != nextText.NumberingStyles ||
                priorText.Styles != nextText.Styles || priorText.Revisions != nextText.Revisions || priorText.EditingProtection != nextText.EditingProtection))
            after = TextHeadingReferences.Refresh(nextText, token);
        token.ThrowIfCancellationRequested();
        return after;
    }

    public EditResult Execute(DocumentEdit edit, string origin = "SDK", string? undoGroup = null)
        => Execute(EditCommand.Create(Snapshot, edit, origin, undoGroup));

    public EditResult RemoveSpreadsheetProtection(Guid? worksheetId, ReadOnlySpan<char> password,
        CancellationToken cancellationToken = default, long? baseRevision = null)
    {
        EnsureWritable();
        var snapshot = Snapshot;
        if (baseRevision.HasValue && baseRevision.Value != snapshot.Revision)
            throw new EditConflictException("文档版本已变化，请重新读取保护设置。");
        if (snapshot.Document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        var key = worksheetId is { } id
            ? workbook.Sheets[DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == id)].Protection?.Key
            : workbook.Protection?.Key;
        cancellationToken.ThrowIfCancellationRequested();
        if (key is not null && !key.Verify(password, cancellationToken))
            throw new SpreadsheetProtectionException(key.CanVerify ? "保护密码不正确。" : "此文件的保护校验格式当前无法验证。", worksheetId);
        cancellationToken.ThrowIfCancellationRequested();
        return Execute(EditCommand.Create(snapshot, new VerifiedProtectionRemoval(worksheetId)));
    }

    /// <summary>Verifies the supplied Word editing password and applies a revision-checked removal.</summary>
    public EditResult RemoveTextEditingProtection(string password, CancellationToken cancellationToken = default, long? baseRevision = null)
    {
        ArgumentNullException.ThrowIfNull(password);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActive();
        if (IsReadOnly) throw new UnauthorizedAccessException("文档以只读方式打开。");
        var snapshot = Snapshot;
        if (baseRevision is { } revision && revision != snapshot.Revision)
            throw new EditConflictException("文档版本已变化，请重新读取编辑限制。");
        if (snapshot.Document is not TextDocument text) throw new InvalidOperationException("当前文档不支持编辑限制。");
        if (text.EditingProtection is not { IsActive: true } protection)
            return new EditResult(snapshot.Revision, false, []);
        if (protection.RequiresNativeUnlock)
        {
            var verifier = protection.GetPasswordVerifier() ??
                throw new WordEditingPasswordException("此文件的编辑限制校验格式当前无法验证。", unsupported: true);
            if (!verifier.Verify(password, cancellationToken))
                throw new WordEditingPasswordException("编辑限制密码不正确。", unsupported: false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Execute(EditCommand.Create(snapshot, new VerifiedTextProtectionRemoval(), "word.editing-protection"));
    }

    public bool Undo() => Traverse(_undo, _redo, forward: false);
    public bool Redo() => Traverse(_redo, _undo, forward: true);

    private bool Traverse(List<HistoryEntry> from, List<HistoryEntry> to, bool forward)
    {
        DocumentSnapshot? updated = null;
        PairedWorkbookHistory? pair;
        lock (_gate)
        {
            EnsureWritable();
            if (from.Count == 0)
                return false;
            pair = from[^1].Pair;
            if (pair is null) updated = TraverseLocked(from, to, forward);
        }
        if (pair is not null) return TraverseWorkbookMove(pair, forward);
        NotifyChange(updated!, forward ? "Redo" : "Undo", []);
        return true;
    }

    private DocumentSnapshot TraverseLocked(List<HistoryEntry> from, List<HistoryEntry> to, bool forward)
    {
        var entry = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(forward ? entry with { BeforeViews = _splitViewOverrides } : entry with { AfterViews = _splitViewOverrides });
        _lastUndoGroup = null;
        var document = forward ? entry.After : entry.Before;
        if (!ReferenceEquals(document, _savedDocument) && document is WorkbookDocument restored &&
            _snapshot.Document is WorkbookDocument current && current.Coordinates?.Revision != restored.Coordinates?.Revision)
            document = WorkbookCoordinateHistory.Untracked(current, restored);
        ReconcileWorksheetViews(_snapshot.Document, document, forward ? entry.AfterViews : entry.BeforeViews);
        return _snapshot = new DocumentSnapshot(_snapshot.Revision + 1, document);
    }

    private void RememberCommand(Guid id)
    {
        _processedOrder.Enqueue(id);
        if (_processedOrder.Count <= IdempotencyLimit) return;
        var expired = _processedOrder.Dequeue();
        _processed.Remove(expired);
        _workbookMoves?.Remove(expired);
    }

    private void ReconcileWorksheetViews(OfficeDocument before, OfficeDocument after,
        ImmutableDictionary<Guid, WorksheetSplitView>? restored = null)
    {
        if (before is not WorkbookDocument previous || after is not WorkbookDocument book || _worksheetTabs is not { } view) return;
        if (!_splitViewOverrides.IsEmpty || restored is { Count: > 0 })
        {
            foreach (var id in _splitViewOverrides.Keys.Concat(restored?.Keys ?? []).Distinct())
            {
                var prior = previous.Sheets.FirstOrDefault(sheet => sheet.Id == id)?.SplitView;
                var current = book.Sheets.FirstOrDefault(sheet => sheet.Id == id)?.SplitView;
                if (ReferenceEquals(prior, current)) continue;
                _splitViewOverrides = current is not null && restored?.GetValueOrDefault(id) is { } saved
                    ? _splitViewOverrides.SetItem(id, saved) : _splitViewOverrides.Remove(id);
            }
        }
        if (previous.Sheets.Length == book.Sheets.Length && previous.Sheets.Zip(book.Sheets).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.Visibility == pair.Second.Visibility)) return;
        int previousIndex = DocumentValidation.FindIndex(previous.Sheets, sheet => sheet.Id == view.ActiveSheetId);
        _worksheetTabs = WorksheetTabs.Normalize(book, view, previousIndex);
        NormalizeWorkbookWindows(previous, book);
    }

    private void EnsureWritable()
    {
        EnsureActive();
        if (IsReadOnly)
            throw new InvalidOperationException("当前文档以只读方式打开。");
    }

    internal void EndSdkEditing()
    {
        lock (_gate)
        {
            Volatile.Write(ref _editingEnded, true);
            _workbookMovesEnded = true;
        }
    }

    internal void EnsureActive()
    {
        if (Volatile.Read(ref _editingEnded))
            throw new DocumentSessionClosedException();
    }

    internal (DocumentSnapshot Snapshot, string? Path, SourceFile? Source, WorkbookSaveView View, OfficePackageEncryption? Protection) Capture()
    {
        lock (_gate)
            return (_snapshot, _path, _source, new(_worksheetTabs, _splitViewOverrides, _workbookWindowChanges), _protection);
    }

    internal void MarkSaved(DocumentSnapshot snapshot, string path, SourceFile source, OfficePackageEncryption? protection)
    {
        lock (_gate)
        {
            _path = path;
            _source = source;
            _protection = protection;
            _displayName = null;
            _savedDocument = snapshot.Document;
            _lastUndoGroup = null;
        }
    }

    /// <summary>Marks an acknowledged snapshot as saved by an external document store.</summary>
    public void AcknowledgeStoredSnapshot(DocumentSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            EnsureActive();
            if (snapshot.Document.Id != _snapshot.Document.Id || snapshot.Revision < 0 || snapshot.Revision > _snapshot.Revision)
                throw new ArgumentException("已保存的快照不属于当前文档会话。", nameof(snapshot));
            _savedDocument = snapshot.Document;
            _lastUndoGroup = null;
        }
    }

    private sealed record HistoryEntry(OfficeDocument Before, OfficeDocument After,
        ImmutableDictionary<Guid, WorksheetSplitView> BeforeViews, ImmutableDictionary<Guid, WorksheetSplitView>? AfterViews = null,
        PairedWorkbookHistory? Pair = null, string? Actor = null, bool OnlyCells = false);
}

internal static class DocumentValidation
{
    internal const int MaximumCells = 750_000;
    internal const int MaximumParagraphCharacters = 4_000_000;
    internal const int MaximumFixedPages = 1_000;

    internal static void Validate(OfficeDocument document)
    {
        if (document.Id == Guid.Empty)
            throw new InvalidDataException("文档标识无效。");

        switch (document)
        {
            case TextDocument text:
                if (text.PunctuationCompression is { } compression && !Enum.IsDefined(compression))
                    throw new InvalidDataException("文档的标点压缩设置无效。");
                if (text.DefaultTabWidth is { } tabWidth && !TextParagraphLayout.ValidDefaultTab(tabWidth))
                    throw new InvalidDataException("默认制表位间距无效。");
                Assets(text.Assets);
                TextBody(text.Paragraphs, text.Tables, text.Assets, text.PagePictures, text.FieldSpans);
                TextNavigation.ValidateBookmarkEnds(text);
                TextFieldSpans.Validate(text);
                TextStyleResolver.Validate(text);
                TextTableStyleResolver.Validate(text);
                TextContentControls.ValidateItems(text.CustomXmlItems);
                if (text.NativeGlossaryXml is not null) TextContentControls.ReadNative(text.NativeGlossaryXml, "glossaryDocument");
                TextNumbering.Validate(text);
                TextComments.Validate(text);
                TextFigures.Validate(text);
                TextProofing.Validate(text.Proofing);
                TextNotes.Validate(text);
                text.FontTable?.Validate();
                TextRevisions.Validate(text);
                TextStructureRevisions.Validate(text);
                TextEditingProtectionPolicy.Validate(text);
                Page(text.Page);
                HeaderFooter(text.HeaderFooter);
                TextSections.Validate(text);
                TextPageDecorationValidation.CheckColor(text.PageBackgroundColor);
                break;
            case WorkbookDocument workbook:
                if (workbook.Coordinates is { } history) WorkbookCoordinateHistory.Validate(history);
                workbook.VbaProject?.Validate();
                if (workbook.GridFont is { } gridFont && (!WorksheetThemeFontFamily.ValidFamily(gridFont.Family) ||
                    gridFont.Points is not (>= 1 and <= 409) || !Enum.IsDefined(gridFont.Theme) || gridFont.Color?.IsValid == false ||
                    gridFont.ThemeScript is { } script && (gridFont.Theme == WorksheetThemeFontRole.None || !WorksheetThemeFontFamily.ValidScript(script))))
                    throw new InvalidDataException("工作簿默认网格字体无效。");
                if (workbook.CellPalette is { IsValid: false })
                    throw new InvalidDataException("工作簿配色无效。");
                if (!Enum.IsDefined(workbook.DateSystem))
                    throw new InvalidDataException("工作簿的日期系统无效。");
                if (!Enum.IsDefined(workbook.ReferenceStyle))
                    throw new InvalidDataException("工作簿的引用样式无效。");
                if (!Enum.IsDefined(workbook.CalculationMode) || workbook.CalculationRevision < 0)
                    throw new InvalidDataException("工作簿的计算设置无效。");
                Sheets(workbook.Sheets);
                WorksheetNamedStyles.Validate(workbook);
                WorkbookWindowViews.Validate(workbook);
                WorksheetCommentRules.Validate(workbook);
                WorksheetProtectionPolicy.Validate(workbook.Protection);
                WorkbookNames.Validate(workbook.DefinedNames, workbook.Sheets);
                WorkbookExternalLinks.Validate(workbook.ExternalLinks);
                WorkbookDataConnections.ValidateConnections(workbook, workbook.DataConnections);
                if (workbook.DataModel is { } model)
                    WorkbookModels.RequireValid(WorkbookModels.Validate(model));
                WorkbookSlicers.Validate(workbook);
                WorksheetCleanup.ValidateDelimitedHistory(workbook.DelimitedImports);
                break;
            case PresentationDocument presentation:
                presentation.ViewSettings?.Validate();
                presentation.VbaProject?.Validate();
                if (!Dimension(presentation.Width) || !Dimension(presentation.Height))
                    throw new InvalidDataException("幻灯片尺寸无效。");
                Assets(presentation.Assets);
                SlideMediaAsset.ValidateAssets(presentation.MediaAssets);
                SlideVisualAsset.ValidateAssets(presentation.VisualAssets);
                Slides(presentation.Slides, presentation.Assets, presentation.MediaAssets, presentation.VisualAssets);
                PresentationSections.Validate(presentation.Sections, presentation.Slides);
                PresentationZooms.Validate(presentation);
                PresentationCustomShows.Validate(presentation.CustomShows, presentation.DefaultCustomShowId, presentation.Slides);
                var showIds = presentation.CustomShows.Select(show => show.Id).ToHashSet();
                if (presentation.Slides.SelectMany(slide => SlideObjectTree.All(slide.Objects))
                    .Any(item => item.ClickAction?.TargetCustomShowId is { } target && !showIds.Contains(target)))
                    throw new InvalidDataException("放映动作引用了不存在的自定义放映。");
                if (presentation.Design is { } design)
                {
                    new SlideDesignProjection(design).ValidateSlides(presentation.Slides);
                    SlideDesignProjection.ValidateArtworkResources(design, presentation.Assets, presentation.VisualAssets);
                }
                else SlideDesignProjection.ValidateWithoutDesign(presentation.Slides);
                if (presentation.NotesPaper is { IsValid: false } || presentation.HandoutPaper is { IsValid: false })
                    throw new InvalidDataException("备注和讲义的母版纸张无效。");
                presentation.NotesMaster?.Validate(presentation);
                presentation.HandoutMaster?.Validate(presentation);
                SlideComments.Validate(presentation.CommentThreads);
                break;
            case PdfDocument pdf when pdf.Bytes.IsDefaultOrEmpty:
                throw new InvalidDataException("PDF 未包含数据。");
        }
    }

    internal static void TextBody(ImmutableArray<TextParagraph> paragraphs, ImmutableArray<TextTable> tables,
        ImmutableDictionary<Guid, RasterAsset> assets, ImmutableArray<TextPagePicture> pagePictures,
        ImmutableArray<TextFieldSpan> fieldSpans = default)
    {
        if (paragraphs.IsDefaultOrEmpty || paragraphs.Length > 100_000 || tables.IsDefault || tables.Length > TextTableHierarchy.MaximumTables)
            throw new InvalidDataException("文档的段落数量超出支持范围。");
        var ids = new HashSet<Guid>();
        var bookmarkNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var anchorIds = paragraphs.Select(paragraph => paragraph.Id).ToHashSet();
        long length = 0;
        int paragraphCount = 0;
        int pictureCount = 0;
        long svgBytes = 0;
        int equationCount = 0;
        int controlCount = 0;
        foreach (var placement in pagePictures)
            if (placement is null || !TextPagePicture.ValidPage(placement.PageNumber) ||
                placement.Picture is not { } picture || !TextPagePicture.ValidAnchor(picture.Anchor) || !ValidPicture(picture))
                throw new InvalidDataException("固定页图片的页码、锚点、尺寸或资源无效。");
        ValidateParagraphs(paragraphs, allowFloatingPictures: true);
        foreach (var table in tables)
        {
            if (table is null || !Unique(table.Id) || table.ParentCellId is null && table.AfterParagraphId is { } anchor && !anchorIds.Contains(anchor)
                || table.ColumnWidths.IsDefaultOrEmpty || table.ColumnWidths.Length > 63 || table.Rows.IsDefaultOrEmpty
                || table.Rows.Length > 12_000 || table.ColumnWidths.Any(width => !double.IsFinite(width) || width is < 1 or > 14_400)
                || table.CellMargins is { IsValid: false } || table.PreferredWidth is { IsValid: false } || !Enum.IsDefined(table.Layout)
                || table.FloatingPosition is { } floating && (!floating.IsValid || table.ParentCellId is not null ||
                    floating.AnchorParagraphId is { } attached && !anchorIds.Contains(attached)))
                throw new InvalidDataException("表格的标识、尺寸或结构无效。");
            foreach (var row in table.Rows)
            {
                if (row is null || !Unique(row.Id) || row.Cells.IsDefaultOrEmpty || row.Cells.Length > table.ColumnWidths.Length ||
                    row.CellMargins is { IsValid: false } || row.Borders?.IsValid(cell: false) == false)
                    throw new InvalidDataException("表格行结构无效。");
                int column = 0;
                foreach (var cell in row.Cells)
                {
                    if (cell is null || !Unique(cell.Id) || cell.ColumnSpan < 1 || cell.ColumnSpan > table.ColumnWidths.Length ||
                        cell.Margins is { IsValid: false } || cell.PreferredWidth is { IsValid: false } ||
                        !Enum.IsDefined(cell.VerticalAlignment) || cell.Borders?.IsValid(cell: true) == false)
                        throw new InvalidDataException("表格单元格结构无效。");
                    column += cell.ColumnSpan;
                    ValidateParagraphs(cell.Paragraphs, allowFloatingPictures: false);
                }
                if (column != table.ColumnWidths.Length)
                    throw new InvalidDataException("表格行的列数不一致。");
            }
            new TextTableGrid(table).Validate();
        }
        if (tables.Any(table => table.ParentCellId.HasValue)) new TextTableHierarchy(tables).Validate();
        if (!fieldSpans.IsDefault)
            foreach (var field in fieldSpans)
                if (field is null || !Unique(field.Id)) throw new InvalidDataException("正文多段域的标识无效。");

        bool Unique(Guid id) => id != Guid.Empty && ids.Add(id);

        bool ValidPicture(TextPicture picture) => Unique(picture.Id) && PictureSource(picture) &&
            Dimension(picture.Width) && Dimension(picture.Height) && double.IsFinite(picture.Rotation) &&
            picture.AlternateText is { Length: <= 4096 } && picture.Crop is not { IsValid: false } &&
            ++pictureCount <= TextPictures.MaximumPictures;

        bool PictureSource(TextPicture picture)
        {
            if (!picture.HasValidSource(assets)) return false;
            if (picture.Svg is { } svg)
            {
                if ((svgBytes += svg.Bytes.Length) > SlideVisualAsset.MaximumTotalBytes)
                    throw new InvalidDataException("文档超出 SVG 资源预算。");
                svg.Validate();
            }
            return true;
        }

        void ValidateParagraphs(ImmutableArray<TextParagraph> content, bool allowFloatingPictures)
        {
            if (content.IsDefaultOrEmpty || (paragraphCount += content.Length) > 100_000)
                throw new InvalidDataException("文档超出段落数量预算。");
            foreach (var paragraph in content)
            {
                if (paragraph is null || !Unique(paragraph.Id) || paragraph.Runs.IsDefault
                    || !Enum.IsDefined(paragraph.Role) || !Enum.IsDefined(paragraph.Alignment) || paragraph.OutlineLevel is < 0 or > 9)
                    throw new InvalidDataException("段落数据无效。");
                foreach (var run in paragraph.Runs)
                {
                    if (run?.Text is null || !ValidTextRunFormat(run.Format))
                        throw new InvalidDataException("字符格式无效。");
                    if (run.Picture is { } picture && (run.Text.Length != 0 || !ValidPicture(picture)
                        || picture.Anchor is { } anchor && (!allowFloatingPictures || !anchor.IsValid)))
                        throw new InvalidDataException("正文图片的标识、尺寸、裁剪、锚点或资源无效。");
                    if (run.Equation is { } equation)
                    {
                        if (run.Picture is not null || run.Text is not "\uFFFC" || !Unique(equation.Id) || ++equationCount > TextEquations.Maximum)
                            throw new InvalidDataException("正文公式的标识、插入位置或数量无效。");
                        TextEquations.Validate(equation.Expression);
                    }
                    if (run.ContentControl is { } control)
                    {
                        if (run.Picture is not null || run.Equation is not null || run.Text is not "\uFFFC" || !Unique(control.Id) ||
                            ++controlCount > TextContentControls.Maximum)
                            throw new InvalidDataException("内容控件的标识、插入位置或数量无效。");
                        if (control.Block && (!allowFloatingPictures || paragraph.Runs.Length != 1))
                            throw new InvalidDataException("块级内容控件需要独立段落。");
                        TextContentControls.Validate(control);
                        if (control.Picture is { } image && (image.Anchor is not null || !ValidPicture(image)))
                            throw new InvalidDataException("图片控件的资源、标识或尺寸无效。");
                    }
                    length += run.Text.Length;
                    if (length > MaximumParagraphCharacters)
                        throw new InvalidDataException("文档超出文字容量。");
                }
                if (paragraph.Layout?.IsValid == false) throw new InvalidDataException("段落的缩进、间距或制表位无效。");
                TextProofing.Validate(paragraph.Proofing);
                TextNavigation.Validate(paragraph, ids, bookmarkNames);
                TextFields.Validate(paragraph, ids);
                TextPhoneticGuides.Validate(paragraph);
            }
        }
    }

    internal static void Page(PageSetup page)
    {
        if (page is null || !Dimension(page.Width) || !Dimension(page.Height)
            || !Margin(page.Left) || !Margin(page.Right) || !Margin(page.Top) || !Margin(page.Bottom)
            || !Margin(page.Gutter)
            || page.Left + page.Right >= page.Width - 36 || page.Top + page.Bottom >= page.Height - 36)
            throw new InvalidDataException("页幅或页边距无效。");

        static bool Margin(double value) => double.IsFinite(value) && value >= 0;
    }

    internal static PageSetup TextPage(PageSetup page, TextPageBinding binding)
    {
        Page(page);
        var resolved = page.ResolveMargins(binding, 1);
        if (resolved.Left + resolved.Right >= page.Width - 36 || resolved.Top + resolved.Bottom >= page.Height - 36)
            throw new InvalidDataException("扣除页边距和装订线后，正文宽度和高度必须大于 36 磅。");
        return resolved;
    }

    internal static void HeaderFooter(PageHeaderFooter? content)
    {
        if (content is null) return;
        if (!double.IsFinite(content.HeaderDistance) || !double.IsFinite(content.FooterDistance) ||
            content.HeaderDistance is < 0 or > 14_400 || content.FooterDistance is < 0 or > 14_400 ||
            content.Bands().Any(band => band.Template is null || band.Template.Length > RunningPageText.MaximumLength ||
                band.Alignment is not (ParagraphAlignment.Left or ParagraphAlignment.Center or ParagraphAlignment.Right) ||
                !RunningPageText.ValidParagraphs(band.FormattedParagraphs)))
            throw new InvalidDataException("页眉、页脚文本或距页边的位置超出支持范围。");
    }

    internal static bool ValidTextRunFormat(TextFormat? format) => format is not null && (format.ExplicitOverrides &
        ~(TextFormatOverride.Bold | TextFormatOverride.Italic | TextFormatOverride.Underline)) == 0 &&
        format.Fonts?.IsValid != false && format.ThemeColor?.IsValid != false &&
        TextCharacterEffects.Valid(format.Highlight, format.CharacterSpacing, format.Baseline, format.Emphasis) &&
        (format.PointSize is null || format.PointSize is >= 1 and <= 400);

    internal static void Sheets(ImmutableArray<Worksheet> sheets)
    {
        if (sheets.IsDefaultOrEmpty || sheets.Length > WorksheetManagement.MaximumSheets)
            throw new InvalidDataException("工作表数量超出支持范围。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<Guid>();
        foreach (var sheet in sheets)
        {
            if (sheet is null || sheet.Id == Guid.Empty || !ids.Add(sheet.Id)
                || !WorksheetManagement.ValidName(sheet.Name) || !names.Add(sheet.Name))
                throw new InvalidDataException("工作表名称或标识无效。");
            if (!Enum.IsDefined(sheet.Visibility) || !WorksheetManagement.ValidTabColor(sheet.TabColor))
                throw new InvalidDataException("工作表可见状态或标签颜色无效。");
            if (sheet.Cells is null || sheet.Cells.Count > MaximumCells)
                throw new InvalidDataException("工作表超出单元格预算。");
            WorksheetChartSheets.Validate(sheet);
            if (!sheet.FrozenPane.IsValid || sheet.FrozenPane.IsActive && sheet.SplitView is not null)
                throw new InvalidDataException("工作表冻结位置超出范围。");
            if (sheet.SplitView is { IsValid: false } || sheet.Viewport is { IsValid: false })
                throw new InvalidDataException("工作表拆分位置或窗格选区无效。");
            WorksheetValidationRules.Validate(sheet.Validations);
            WorksheetMerges.Validate(sheet.Merges);
            WorksheetConditionalFormats.Validate(sheet.ConditionalFormats);
            WorksheetProtectionPolicy.Validate(sheet.Protection);
            WorksheetProtectionPolicy.ValidateRanges(sheet.EditableRanges);
            WorksheetFilters.Validate(sheet.AutoFilter, sheet.ManuallyHiddenRows);
            if (sheet.SortState is { } sort && !WorksheetSorting.Valid(sort))
                throw new InvalidDataException("工作表的排序范围或排序键无效。");
            WorksheetOutline.Validate(sheet.Outline, sheet.ManuallyHiddenColumns);
            WorksheetPrintSettings.Validate(sheet.PrintSettings);
            WorksheetGridLayout.Validate(sheet);
            long importedProjections = 0, calculatedProjections = 0;
            foreach (var (address, cell) in sheet.Cells)
            {
                Cell(address, cell ?? throw new InvalidDataException("单元格为空。"));
                importedProjections += cell.ImportedArrayCache?.Values.Length ?? 0;
                calculatedProjections += cell.CalculatedCache?.Array?.Values.Length ?? 0;
                if (importedProjections > MaximumCells || calculatedProjections > MaximumCells)
                    throw new InvalidDataException("工作表的公式结果超出缓存预算。");
            }
        }
        if (!sheets.Any(sheet => sheet.IsVisible))
            throw new InvalidDataException("工作簿必须保留一张可见工作表。");
        foreach (var sheet in sheets)
            if (sheet.AdvancedFilter is { } advanced && !WorksheetAdvancedFilters.Valid(sheet, advanced, ids))
                throw new InvalidDataException("高级筛选的数据区域、条件或隐藏行无效。");
        WorkbookTables.Validate(sheets);
        WorkbookLegacyArrays.Validate(sheets);
        WorkbookDataTables.Validate(sheets);
        WorkbookScenarios.Validate(sheets);
        WorkbookPivots.Validate(sheets);
        WorkbookCharts.Validate(sheets);
        WorksheetDrawings.Validate(sheets);
        WorksheetEmbeddedObjects.Validate(sheets);
        WorksheetRichValueBudget.Check(sheets);
        WorkbookSparklines.Validate(sheets);
        WorksheetNotes.Validate(sheets);
    }

    internal static void Cell(CellAddress address, Cell? cell)
    {
        if (!address.IsValid || (cell != null && (cell.Input is null || cell.Input.Length > 32_767
            || !Enum.IsDefined(cell.ValueKind) || cell.Style is { } style &&
            (!Enum.IsDefined(style.NumberFormat) || !style.IsTextLayoutValid() || !WorksheetNumberFormatting.IsValid(style) ||
                style.PatternFill?.IsValid == false || style.Borders?.IsValid == false || style.FontDetails?.IsValid == false ||
                style.NamedStyle is { } link && (!WorksheetNamedStyles.ValidName(link.Name) || !WorksheetNamedStyles.ValidParts(link.Inherited)))
            || cell.ImportedCache is { Length: > 32_767 } || cell.ImportedCacheKind is { } cacheKind && !Enum.IsDefined(cacheKind)
            || cell.CalculatedCache is { IsValid: false } || cell.ImportedArrayCache is { IsValid: false })))
            throw new InvalidDataException("单元格地址、内容长度或类型无效。");
        if (cell?.RichValue is { } value)
        {
            if (cell.Input != value.DisplayName || cell.ValueKind != CellValueKind.Text || cell.RichText is not null ||
                cell.ImportedCache is not null || cell.ImportedCacheKind is not null || cell.CalculatedCache is not null ||
                cell.ImportedArrayCache is not null || cell.FormulaResultUnverified)
                throw new InvalidDataException("丰富数据的显示文字、单元格类型或缓存不一致。");
            value.Validate();
        }
        if (cell?.RichText is { } rich)
        {
            if (cell.ValueKind != CellValueKind.Text || cell.ImportedCache is not null || cell.ImportedCacheKind is not null)
                throw new InvalidDataException("字符片段只适用于文字单元格。");
            rich.Validate(cell.Input);
        }
    }

    internal static void Slides(ImmutableArray<Slide> slides, ImmutableDictionary<Guid, RasterAsset> assets,
        ImmutableDictionary<Guid, SlideMediaAsset> mediaAssets, ImmutableDictionary<Guid, SlideVisualAsset> visualAssets)
    {
        if (slides.IsDefaultOrEmpty || slides.Length > 2_000)
            throw new InvalidDataException("幻灯片数量超出支持范围。");
        var ids = new HashSet<Guid>();
        var slideIds = slides.Where(slide => slide is not null).Select(slide => slide.Id).ToHashSet();
        long tableCells = 0;
        long chartCells = 0;
        int equations = 0;
        foreach (var slide in slides)
        {
            if (slide is null || slide.Id == Guid.Empty || !ids.Add(slide.Id) || slide.Objects.IsDefault || slide.Objects.Length > SlideObjectTree.MaximumObjects
                || slide.Notes is null || slide.Notes.Length > 100_000)
                throw new InvalidDataException("幻灯片结构无效。");
            slide.Transition?.Validate();
            SlideAnimations.Validate(slide.Animations, slide.Objects);
            if (slide.Rehearsal is { } rehearsal && rehearsal.AdvanceDelay(slide.Animations) != slide.Transition?.AdvanceAfterMilliseconds)
                throw new InvalidDataException("排练计时与当前的推进时间不一致。");
            int objectCount = 0;
            foreach (var item in SlideObjectTree.All(slide.Objects))
            {
                if (++objectCount > SlideObjectTree.MaximumObjects)
                    throw new InvalidDataException("幻灯片对象数量超出支持范围。");
                if (item?.ClickAction is { } action && (!action.IsValid || action.TargetSlideId is { } target && !slideIds.Contains(target)))
                    throw new InvalidDataException("放映动作或目标幻灯片无效。");
                if (item?.Bounds is not { } bounds || item.Id == Guid.Empty || !ids.Add(item.Id) || item.Text is null
                    || item.Text.Length > 65_535 || !double.IsFinite(item.PointSize) || item.PointSize is < 1 or > 400
                    || !Enum.IsDefined(item.Kind) || !Enum.IsDefined(item.Alignment)
                    || !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
                    (item.Kind == SlideObjectKind.Group || item.Connector is not null
                        ? !SlideObjectTree.ValidFrame(bounds) : !Dimension(bounds.Width) || !Dimension(bounds.Height))
                    || !double.IsFinite(item.Rotation) || item.AlternateText is null
                    || item.AlternateText.Length > 4096 || item.MorphKey is { } morphKey && !SlideMorphKeys.IsValid(morphKey) ||
                    (item.Name is { } name && (item.Group is not null || !SlideObjectTree.ValidName(name))) ||
                    (item.Kind == SlideObjectKind.Table) != (item.Table is not null) ||
                    (item.Kind == SlideObjectKind.Chart) != (item.Chart is not null) ||
                    (item.Kind == SlideObjectKind.Media) != (item.Media is not null) ||
                    (item.Kind == SlideObjectKind.Group) != (item.Group is not null) ||
                    (item.Group is { } group && (!SlideObjectTree.ValidName(group.Name) || !SlideObjectTree.ValidFrame(group.ChildBounds) ||
                        group.Children.IsDefaultOrEmpty || item.Text.Length != 0 || item.TextBox is not null || item.Design is not null)) ||
                    (item.Kind == SlideObjectKind.Image && item.AssetId is null && item.Visual is null) ||
                    (item.Visual is not null && item.Kind != SlideObjectKind.Image) ||
                    (item.Effects is not null && !SlideShapeEffects.HasContainer(item)) ||
                    (item.PictureOpacity is { } opacity && (!(opacity is >= 0 and <= 1) ||
                        item.Kind != SlideObjectKind.Image || item.Visual is { Kind: not SlideVisualKind.Svg })) ||
                    !SlidePictureGeometry.ValidMask(item) ||
                    (item.AssetId is { } assetId && (item.Kind is not (SlideObjectKind.Image or SlideObjectKind.Media) || !assets.ContainsKey(assetId))) ||
                    !SlidePictureAssets.ValidOriginal(item, assets) ||
                    (item.Crop is { } crop && (item.AssetId is null && item.Visual is null || !crop.IsValid)))
                    throw new InvalidDataException("幻灯片对象的几何或文字数据无效。");
                if (item.Group is { Diagram: { } diagram } diagramGroup)
                {
                    if (diagramGroup.ChildBounds.Width <= 0 || diagramGroup.ChildBounds.Height <= 0)
                        throw new InvalidDataException("图示坐标范围无效。");
                    diagram.Read(diagramGroup);
                }
                item.TextBox?.Validate();
                if (item.RichText is { } richText)
                {
                    richText.Validate();
                    if ((equations += richText.EquationCount) > TextEquations.Maximum)
                        throw new InvalidDataException("演示文件超出可编辑公式数量。");
                    if (item.Kind is not (SlideObjectKind.Text or SlideObjectKind.Rectangle or SlideObjectKind.Ellipse) || item.Text != richText.PlainText)
                        throw new InvalidDataException("幻灯片富文本与对象的文字内容不一致。");
                }
                item.Media?.Validate(mediaAssets);
                item.Visual?.Validate(visualAssets);
                if (item.Chart is { } chart)
                {
                    chart.Validate();
                    chartCells += (long)chart.Categories.Length * (chart.Series.Length + 1);
                    if (chartCells > SlideChart.MaximumDocumentCells)
                        throw new InvalidDataException("演示文稿超出图表数据预算。");
                }
                if (item.Table is { } table)
                {
                    table.Validate();
                    tableCells += (long)table.RowCount * table.ColumnCount;
                    if (tableCells > SlideTable.MaximumDocumentCells)
                        throw new InvalidDataException("演示文稿超出表格单元格预算。");
                }
                SlidePictureAssets.ValidateBullets(SlidePictureAssets.Bullets(item), assets);
            }
            SlideConnectorGeometry.ValidateLayer(slide.Objects);
        }
    }

    private static bool Dimension(double value) => double.IsFinite(value) && value is > 0 and <= 14_400;

    internal static void AssetBudget(ImmutableDictionary<Guid, RasterAsset> assets)
    {
        if (assets is null || assets.Count > 2000 ||
            assets.Values.Sum(asset => asset is null || asset.Bytes.IsDefault ? 0L : asset.Bytes.Length) > RasterAsset.MaximumTotalBytes)
            throw new InvalidDataException("文档超出图片资源总预算。");
    }

    private static void Assets(ImmutableDictionary<Guid, RasterAsset> assets)
    {
        AssetBudget(assets);
        foreach (var (id, asset) in assets)
        {
            if (asset is null || asset.Id != id)
                throw new InvalidDataException("图片资产标识无效。");
            asset.Validate();
        }
    }

    internal static int IndexOf<T>(ImmutableArray<T> items, Predicate<T> predicate)
    {
        int index = FindIndex(items, predicate);
        return index >= 0 ? index : throw new EditConflictException("编辑目标已不存在。");
    }

    internal static int FindIndex<T>(ImmutableArray<T> items, Predicate<T> predicate)
    {
        for (int i = 0; i < items.Length; i++)
            if (predicate(items[i]))
                return i;
        return -1;
    }
}
