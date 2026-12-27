using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

[TemplatePart(Name = "PART_CellDataCard", Type = typeof(CellDataCard))]
[TemplatePart(Name = "PART_ExcelSearchPane", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_SheetSearch", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_ExcelSearchResults", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_CommentDraft", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_CommentMessages", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_ChartSheetView", Type = typeof(WorksheetChartView))]
[TemplatePart(Name = "PART_ChartSheetViewport", Type = typeof(ScrollViewer))]
[TemplatePart(Name = "PART_DataConnectionCredential", Type = typeof(PasswordBox))]
public partial class ExcelEditor : DocumentPane, ICellGridEditHost
{
    private readonly SheetTools _tools;
    private readonly Dictionary<Guid, SheetViewState> _views = [];
    private CellGrid? _grid;
    private TextBox? _addressBox;
    private TextBox? _searchBox;
    private PasswordBox? _protectionPassword;
    private WorkbookDocument? _workbook;
    private WorkbookCalculation? _calculation;
    private Guid _selectedSheet;
    private bool _reviewingClipboard;

    static ExcelEditor() => DefaultStyleKeyProperty.OverrideMetadata(typeof(ExcelEditor), new FrameworkPropertyMetadata(typeof(ExcelEditor)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DataModelTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ModelVisualRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SheetTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FormulaHintView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FormulaDiagnosticView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SortTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SortTools.SortKeyRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SortTools.SortFieldChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SheetTab))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ManagementTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ManagedSheetRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SheetColorChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SheetCopyNameRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DefinedNameTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DefinedNameRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ValidationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalCopyTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PivotTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlicerTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlicerConnectionOption))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlicerCardModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SlicerTile))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FilterTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FilterDateChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FilterVisualChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AdvancedFilterTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PrintTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PageBreakTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PageBandTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalDataBars))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalDataBars.BarColor))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalDataBars.BarPreset))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(BarThreshold))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalIconSetChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalIconChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalTools.ConditionalIconBand))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ProtectionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CleanupTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CleanupTools.DelimitedColumnRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CleanupTools.DelimitedHistoryRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CleanupTools.QuickFillChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CleanupTools.QuickFillSample))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ChartTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PivotChartTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PivotChartFieldBarModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PivotChartFieldButton))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PivotChartMemberOption))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NoteTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NoteLocation))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CommentTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CommentMessageRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorksheetCleanupCell))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FormulaAuditTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FunctionCompatibilityTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FunctionCompatibilityRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ExternalLinkTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DataConnectionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DataConnectionTools.RefreshRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DataConnectionTools.QueryStepEditor))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DataConnectionTools.QueryStepEditor.AggregateEditor))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FormulaAuditRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OutlineTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(GoalSeekTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SolverTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SolverRule))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SolverRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AnalysisTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AnalysisMetric))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorkbookCalculationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ArrayFormulaTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DataTableTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ScenarioTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ScenarioInputRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ScenarioChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ScenarioSummaryRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ScenarioSummaryValue))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SparklineTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DrawingTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DrawingEntry))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OutlineRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PasteTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RangeFillTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NumberFormatTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AlignmentTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DecorationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DecorationColorInput))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FontStyleTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CellRichTextTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DataCardTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(EmbeddedTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FontStyleOption))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SearchTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SearchRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NavigationTools))]
    public ExcelEditor() : base(DocumentKind.Workbook)
    {
        _tools = new SheetTools(this);
        SizeChanged += (_, _) => _tools.UpdateBarWidth(ActualWidth);
        TemplateState = _tools;
    }

    public override void OnApplyTemplate()
    {
        if (_grid is not null && _boundSplit is null && ActiveSheet is not null)
            _views[_selectedSheet] = _grid.Capture();
        UnbindPaneParts();
        if (_protectionPassword is not null) _protectionPassword.Password = "";
        UnbindFormulaBox();
        if (_addressBox is not null)
            _addressBox.KeyDown -= AddressKey;
        _tools.DataCards.Close();
        _tools.Embedded.Close();
        ClearDrawingViews();
        base.OnApplyTemplate();
        BindPaneParts();
        BindChartSheetParts();
        _dataCard = GetTemplateChild("PART_CellDataCard") as CellDataCard;
        _cellRichTextPane = GetTemplateChild("PART_CellRichText") as CellRichTextPane;
        _cellRichTextPane?.SetTemplateState(_tools.RichCells, _tools.RichCells.AcceptContent);
        _commentDraft = GetTemplateChild("PART_CommentDraft") as TextBox;
        _commentMessages = GetTemplateChild("PART_CommentMessages") as ListBox;
        BindFormulaBox();
        _addressBox = GetTemplateChild("PART_Address") as TextBox;
        BindSearch();
        _protectionPassword = GetTemplateChild("PART_ProtectionPassword") as PasswordBox;
        _tools.DataConnections.BindCredential(GetTemplateChild("PART_DataConnectionCredential") as PasswordBox);
        if (_addressBox is not null)
            _addressBox.KeyDown += AddressKey;
        BindGrid(resetView: true);
        _tools.RefreshSplitCommands();
        _tools.Cleanup.UpdateCommands();
        _tools.Charts.Refresh();
        _tools.Drawings.Refresh();
        _tools.Notes.RefreshCommands();
        _tools.Comments.RefreshCommands();
        _tools.Audit.RefreshSelection();
        _tools.ExternalLinks.Requery();
        _tools.Outline.Refresh();
    }

    protected override void Refresh(DocumentSnapshot snapshot)
    {
        if (snapshot.Document is not WorkbookDocument book)
            return;
        var previous = _workbook;
        var mergedSelections = CaptureMergedSelections(previous, book, snapshot.Revision);
        _workbook = book;
        if (previous?.Id == book.Id && previous.ReferenceStyle != book.ReferenceStyle)
        {
            _tools.ArrayFormulas.RefreshFormulaPresentation(FormulaLocale, previous.ReferenceStyle);
            _tools.Names.RefreshFormulaPresentation(FormulaLocale, previous.ReferenceStyle);
            _tools.Validation.RefreshFormulaPresentation(FormulaLocale, previous.ReferenceStyle);
        }
        _displayedFunctions = _functionSession?.FunctionResults(snapshot);
        _calculation = _displayedFunctions ?? _calculation?.WithDocument(book) ?? new WorkbookCalculation(book);
        _tabSelection = Session?.GetWorksheetTabs(ScopedWorkbookWindowId) ?? WorksheetTabs.Normalize(book, book.TabSelection);
        bool reset = _selectedSheet != _tabSelection.ActiveSheetId;
        if (reset)
        {
            if (previous?.Id == book.Id && previous.Sheets.Any(sheet => sheet.Id == _selectedSheet && !sheet.IsChartSheet) && _grid is { } grid)
                _views[_selectedSheet] = grid.Capture();
            _tools.SortOpen = false;
            _selectedSheet = _tabSelection.ActiveSheetId;
            _groupAnchor = _selectedSheet;
            _tools.Charts.ResetSheet();
            _tools.Drawings.Reset();
            _tools.Notes.ResetSheet();
        }
        BindGrid(reset);
        if (!reset && mergedSelections is not null) RestoreMergedSelections(mergedSelections);
        _tools.Validation.RefreshRevision(snapshot);
        _tools.RefreshSheets(book.Sheets, _selectedSheet);
        _tools.Names.Refresh();
        _tools.Conditions.Refresh();
        _tools.Filters.Refresh();
        _tools.Print.Refresh();
        _tools.PageBreaks.Refresh();
        _tools.Cleanup.Refresh(snapshot);
        _tools.GoalSeek.Refresh(snapshot);
        _tools.Calculation.Refresh();
        _tools.ArrayFormulas.Refresh();
        _tools.DataTables.Refresh();
        _tools.Scenarios.Refresh(snapshot);
        _tools.Sparklines.Refresh();
        _tools.Charts.Refresh();
        _tools.Drawings.Refresh();
        _tools.ExternalLinks.UpdateWorkbook();
        _tools.DataConnections.UpdateWorkbook(snapshot);
        _tools.DataModel.Refresh(snapshot);
        _tools.Search.OnRevision(snapshot.Revision);
    }

    protected override void SessionChanged()
    {
        _tools.DataCards.Close();
        _tools.Embedded.Close();
        _customFunctions = null;
        ObserveFunctionSession(SdkSession);
        ResetCellEdit();
        _formulaTarget = null;
        ObserveWorksheetTabs();
        _views.Clear();
        _tools.Filters.ResetProfiles();
        CancelSelectionSummary();
        _tools.Navigation.Close();
        _tools.Search.Close(restoreFocus: false);
        _tools.Management.Close();
        CancelCut();
        _tools.RangeFill.Close();
        _tools.NumberFormats.Close();
        _tools.Alignment.Close();
        _tools.Decoration.Close();
        _tools.FontStyles.Close();
        _tools.SortOpen = false;
        _tools.Protection.Close();
        _tools.Cleanup.Close();
        _tools.GoalSeek.Close();
        _tools.Calculation.Close();
        _tools.ArrayFormulas.Close();
        _tools.DataTables.Close();
        _tools.Scenarios.Close();
        _tools.Sparklines.Close();
        _tools.Slicers.Close();
        _tools.Charts.ResetSheet();
        _tools.Drawings.Reset();
        _tools.Notes.ResetSheet();
        _tools.Comments.Reset();
        _tools.Audit.Reset();
        _tools.ExternalLinks.Close();
        _tools.DataConnections.ResetSession();
        _tools.DataModel.Close();
        _tools.Validation.ResetValidationCircles();
        _tools.Filters.Close();
        _tools.Validation.DismissReview(restoreFocus: false);
        _dimensionRequests.Cancel();
        _calculation = null;
        if (Session is null)
        {
            _workbook = null;
            _tools.PasteSpecial.Close();
            BindGrid(resetView: true);
            ClearDrawingViews();
            _tools.RefreshSheets([], Guid.Empty);
            _tools.Names.Refresh();
            _tools.Conditions.Refresh();
            _tools.Address = "";
            SetStatus("");
            SetSelectionSummary("");
        }
        _tools.RefreshCommands();
    }

    protected override void OnZoomChanged()
    {
        if (!_restoringWorkbookZoom)
        {
            ZoomWorksheetPanes();
            RecordWorkbookViewport(zoomChanged: true);
        }
        SizeChartSheet();
    }

    public override void Activate()
    {
        if (_tools.Search.IsOpen) _searchBox?.Focus();
        else FocusCurrentSheet();
    }
    public override void Find() => OpenSearch(replace: false);

    private Worksheet? ActiveTab => _workbook?.Sheets.FirstOrDefault(sheet => sheet.Id == _selectedSheet && sheet.IsVisible);
    private Worksheet? ActiveSheet => ActiveTab is { IsChartSheet: false } grid ? grid : null;
    private bool CanEdit => Session is { IsReadOnly: false };
    private bool CanEditStructure => CanEdit && !HasSheetGroup && _workbook?.Protection?.LockStructure != true;

    private void BindGrid(bool resetView)
    {
        _localizedFormulas.Clear();
        if (resetView && ActiveTab is { } tab) RestoreWorkbookZoom(tab);
        RefreshChartSheet();
        BindWorksheetPanes(ActiveSheet, resetView);
        _tools.RefreshSplitCommands();
        _tools.RefreshReferenceStyle();
        if (_grid is null)
            return;
        if (_formulaBox is not null)
            _formulaBox.IsReadOnly = !CanEdit;
        RefreshCutOutline(Session?.Snapshot);
        UpdateSelection();
    }

    private void SelectSheet(Guid sheet, bool fromSearch = false)
    {
        if (sheet == _selectedSheet || _workbook?.Sheets.Any(item => item.Id == sheet && item.IsVisible) != true)
            return;
        _groupAnchor = sheet;
        SelectWorksheetTabs(sheet, [sheet], fromSearch);
    }

    private void ActivateWorksheet(Guid sheet, bool fromSearch)
    {
        if (_workbook is not { } workbook) return;
        if (_grid is not null && ActiveSheet is not null)
        {
            var previous = _grid.Capture();
            _views[_selectedSheet] = previous;
            if (HasSheetGroup && _tabSelection!.SelectedSheetIds.Contains(_selectedSheet))
                _views[sheet] = _views.GetValueOrDefault(sheet) with
                {
                    Anchor = previous.Anchor, Edge = previous.Edge, Axis = previous.Axis, AdditionalAreas = previous.AdditionalAreas,
                    ExplicitArea = previous.ExplicitArea
                };
        }
        _tools.Protection.Close();
        _tools.Cleanup.Close();
        _tools.GoalSeek.Close();
        _selectedSheet = sheet;
        _tools.Charts.ResetSheet();
        _tools.Drawings.Reset();
        _tools.Notes.ResetSheet();
        _tools.SortOpen = false;
        _tools.FreezeOpen = false;
        _tools.SplitOptionsOpen = false;
        _tools.NumberFormats.Close();
        _tools.Alignment.Close();
        _tools.Decoration.Close();
        _tools.FontStyles.Close();
        BindGrid(resetView: true);
        if (ActiveSheet is { } active) _tools.Scenarios.Sync(active);
        _tools.RefreshSheets(workbook.Sheets, _selectedSheet);
        _tools.Conditions.Refresh();
        _tools.Filters.Refresh();
        _tools.Print.Refresh();
        _tools.PageBreaks.Refresh();
        if (!fromSearch)
        {
            _tools.Search.OnSheetChange();
            FocusCurrentSheet();
        }
    }

    private void AddSheet()
    {
        if (_workbook is null || !CanEditStructure || !TryCommitPendingInput())
            return;
        var sheet = Worksheet.Create(WorksheetManagement.UnusedSheetName(_workbook.Sheets));
        if (Execute(new AddWorksheet(sheet)))
            SelectSheet(sheet.Id);
    }

    private void Fill(string mode)
    {
        if (!TryCommitPendingInput() || !RequireSingleArea()) return;
        if (CanEdit && _grid is { } grid && ActiveSheet is { } sheet && Enum.TryParse<FillDirection>(mode, out var direction))
        {
            var range = grid.Selection;
            if (HasSheetGroup) ApplyGroupCells(range.Count, (book, member) => new FillRange(member.Id, range, direction).Prepare(book));
            else Execute(new FillRange(sheet.Id, range, direction));
            Activate();
        }
    }

    private void FreezeSheet(string command)
    {
        if (!TryCommitPendingInput()) return;
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid) return;
        if (command == "Selection" && grid.Anchor == default)
        {
            Report?.Invoke("请选择冻结交界处右下方的单元格。");
            return;
        }
        if (Session is { } session && ScopedWorkbookWindowId is { } id)
        {
            foreach (var member in WorksheetTabs.SelectedGrids(_workbook!, _tabSelection!.SelectedSheetIds))
            {
                var view = WorksheetView(member);
                var frozen = Freeze(view.FrozenPane);
                session.SetAdditionalWorksheetWindowState(id, member.Id, view with { FrozenPane = frozen, SplitView = null });
            }
        }
        else if (HasSheetGroup) ApplyGroupEdits(member => [new SetFrozenPane(member.Id, Freeze(member.FrozenPane))]);
        else Execute(new SetFrozenPane(sheet.Id, Freeze(sheet.FrozenPane)));

        FrozenWorksheetPane Freeze(FrozenWorksheetPane pane) => command switch
        {
            "Row" => new(1, pane.Columns),
            "Column" => new(pane.Rows, 1),
            "Selection" => new(grid.Anchor.Row, grid.Anchor.Column),
            _ => default
        };
    }

    private void EditStructure(string operation)
    {
        if (!TryCommitPendingInput() || !RequireSingleArea()) return;
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid) return;
        var range = grid.Selection;
        if (operation is "MoveRows" or "MoveColumns")
        {
            MoveSelectedAxis(sheet, grid, range, operation == "MoveRows" ? WorksheetAxis.Row : WorksheetAxis.Column);
            return;
        }
        int rows = range.Bottom - range.Top + 1, columns = range.Right - range.Left + 1;
        var edit = Plan(sheet);
        if (edit is null) return;
        if (HasSheetGroup) ApplyGroupEdits(member => [Plan(member)!]);
        else if (Execute(edit)) Activate();

        DocumentEdit? Plan(Worksheet member) => operation switch
        {
            "InsertRows" => new InsertWorksheetAxis(member.Id, WorksheetAxis.Row, range.Top, rows),
            "InsertColumns" => new InsertWorksheetAxis(member.Id, WorksheetAxis.Column, range.Left, columns),
            "DeleteRows" => new DeleteWorksheetAxis(member.Id, WorksheetAxis.Row, range.Top, rows),
            "DeleteColumns" => new DeleteWorksheetAxis(member.Id, WorksheetAxis.Column, range.Left, columns),
            _ => null
        };
    }

    private void EditAxisVisibility(string operation)
    {
        if (!TryCommitPendingInput() || !CanEdit || ActiveSheet is not { IsChartSheet: false } sheet || _grid is not { } grid) return;
        var axis = operation is "HideRows" or "ShowRows" ? WorksheetAxis.Row : WorksheetAxis.Column;
        bool hidden = operation is "HideRows" or "HideColumns";
        var areas = grid.SelectionSet.Areas;
        var edit = new SetWorksheetAxisVisibility(sheet.Id, axis, areas, hidden);
        if (HasSheetGroup) ApplyGroupEdits(member => [edit with { SheetId = member.Id }]);
        else if (Execute(edit)) Activate();
    }

    private void MoveSelectedAxis(Worksheet sheet, CellGrid grid, CellRange selection, WorksheetAxis axis)
    {
        bool rows = axis == WorksheetAxis.Row;
        string label = (rows ? _tools.MoveBeforeRow : _tools.MoveBeforeColumn).Trim();
        int before;
        if (label == "末尾") before = rows ? CellAddress.RowCount : CellAddress.ColumnCount;
        else if (!WorkbookReferences.TryRangeAxis(label, out var parsed, out before) || parsed != axis)
        {
            SetStatus(rows ? "请输入有效的目标行号或「末尾」。" : "请输入有效的目标列标或「末尾」。");
            return;
        }

        int first = rows ? selection.Top : selection.Left;
        int count = (rows ? selection.Bottom : selection.Right) - first + 1;
        var move = new WorksheetAxisMove(first, count, before);
        if (move.IsIdentity)
        {
            SetStatus(rows ? "选中的行已在目标位置。" : "选中的列已在目标位置。");
            return;
        }
        if (Session?.Snapshot is not { } snapshot) return;
        var edit = new MoveWorksheetAxis(sheet.Id, axis, first, count, before);
        if (HasSheetGroup) ApplyGroupPlan(snapshot, targets => new EditBatch([.. targets.Select(member => edit with { SheetId = member.Id })]), SelectMoved);
        else SubmitValidatedInput(edit, SelectMoved, snapshot);

        void SelectMoved()
        {
            int start = move.Map(first);
            grid.SelectAxis(axis, start, start + count - 1);
            Activate();
            SetStatus(rows ? "已移动选中的行" : "已移动选中的列");
        }
    }

    private void ApplyRowHeight()
    {
        if (!TryCommitPendingInput()) return;
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid) return;
        string text = _tools.RowHeightText.Trim();
        double? height = text.Length == 0 ? null :
            double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out double value) ? value : double.NaN;
        int row = grid.Anchor.Row;
        if (HasSheetGroup) ApplyGroupEdits(member => [new SetWorksheetRowHeight(member.Id, row, height)]);
        else Execute(new SetWorksheetRowHeight(sheet.Id, row, height));
    }

    private void ApplyColumnWidth()
    {
        if (!TryCommitPendingInput()) return;
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid) return;
        string text = _tools.ColumnWidthText.Trim();
        double? width = text.Length == 0 ? null :
            double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out double value) ? value : double.NaN;
        int column = grid.Anchor.Column;
        if (HasSheetGroup) ApplyGroupEdits(member => [new SetWorksheetColumnWidth(member.Id, column, width)]);
        else Execute(new SetWorksheetColumnWidth(sheet.Id, column, width));
    }

    private void EditMerges(string operation)
    {
        if (operation is "Across" or "ResetAcross")
        {
            Format(operation);
            return;
        }
        if (!TryCommitPendingInput() || !RequireSingleArea()) return;
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid) return;
        var range = grid.Selection;
        if (range.Count < 2 && operation != "Unmerge")
        {
            Report?.Invoke("请选择至少两个单元格。");
            return;
        }
        if (HasSheetGroup) ApplyGroupEdits(Plan);
        else if (Execute(new EditBatch([.. Plan(sheet)]))) Activate();

        IEnumerable<DocumentEdit> Plan(Worksheet member)
        {
            var affected = member.Merges.Where(merge => merge.Range.Intersects(range));
            if (operation == "Unmerge")
                return affected.Select(merge => new DeleteWorksheetMerge(member.Id, merge.Id));
            var matching = affected.FirstOrDefault(item => range.Top == item.Range.Top && range.Bottom == item.Range.Bottom &&
                range.Left == item.Range.Left && range.Right == item.Range.Right);
            return [new SetWorksheetMerge(member.Id, matching ?? new WorksheetMerge(Guid.NewGuid(), range), Center: operation == "Center")];
        }
    }

    private void UpdateSelection()
    {
        _tools.Navigation.Refresh();
        _tools.DataCards.Refresh();
        _tools.Embedded.Refresh();
        RefreshViewNotice();
        if (_grid is not { } grid || ActiveSheet is not { } sheet)
        {
            ClearFormulaTarget();
            CancelSelectionSummary();
            return;
        }
        var selection = grid.SelectionSet;
        _tools.Address = DisplaySelectionAddress(selection, grid.Anchor);
        RefreshSelectionSummary(sheet, selection);
        var active = sheet.Cells.GetValueOrDefault(grid.Anchor);
        var spill = _calculation?.SpillAt(sheet.Id, grid.Anchor);
        var pivot = sheet.PivotAt(grid.Anchor);
        var fixedArray = sheet.ArrayFormulaAt(grid.Anchor);
        var dataTable = sheet.DataTableAt(grid.Anchor);
        bool spillDestination = spill is not null && spill.Anchor != grid.Anchor;
        bool formulaHidden = (active?.IsFormula == true || fixedArray is not null) &&
            !WorksheetProtectionPolicy.CanShowFormula(sheet, fixedArray?.Anchor ?? grid.Anchor);
        bool cellUnlocked = WorksheetProtectionPolicy.CanWriteCell(sheet, grid.Anchor);
        bool formulaReadOnly = !CanEdit || !cellUnlocked || formulaHidden || spillDestination || pivot is not null ||
            fixedArray is not null || dataTable is not null;
        var formula = spillDestination || dataTable is not null ? grid.Display(grid.Anchor) : formulaHidden ? "" :
            fixedArray is not null ? "{" + PresentFormula(sheet.Cells[fixedArray.Anchor].Input, fixedArray.Anchor) + "}" :
            active is { IsFormula: true } ? PresentFormula(active.Input, grid.Anchor) :
            active is { IsFormula: false, Style.NumberFormat: CellNumberFormat.Date or CellNumberFormat.Time or CellNumberFormat.DateTime }
            && active.Style is { NumberFormatCode: null, BuiltInNumberFormatId: null }
            && _calculation is { } calculation && calculation.Value(sheet.Id, grid.Anchor) is { Kind: FormulaValueKind.Number, Number: >= 0 } serial
            ? serial.Display(active.Style, culture: null, calculation.DateSystem) : active?.Input ?? "";
        UpdateFormulaTarget(sheet, grid, formula, formulaReadOnly);
        var selected = grid.Selection;
        _tools.PasteSpecial.RefreshTarget();
        _tools.RangeFill.Refresh();
        _tools.NumberFormats.RefreshSelection();
        _tools.Alignment.RefreshSelection();
        _tools.Decoration.RefreshSelection();
        _tools.FontStyles.RefreshSelection();
        _tools.RichCells.Refresh();
        _tools.RefreshRowHeight(sheet, grid.Anchor.Row);
        _tools.RefreshColumnWidth(sheet, grid.Anchor.Column);
        var reading = active?.ImportedCache is not null || fixedArray is not null || dataTable is not null || _workbook?.ExternalLinks.IsEmpty == false ||
            _displayedFunctions is not null && active?.IsFormula == true ||
            _workbook?.CalculationMode == WorkbookCalculationMode.Manual && (active?.IsFormula == true || spillDestination)
            ? _calculation?.Inspect(sheet.Id, grid.Anchor) : null;
        bool stale = reading?.ImportedStaleValue is not null;
        bool externalStale = reading is { ExternalSources.IsEmpty: false } observation &&
            observation.ExternalSources.Any(source => source.State != WorkbookExternalLinkState.Verified);
        _tools.Validation.Refresh(sheet, grid.Anchor, selected);
        _tools.Conditions.CopyRules.Requery();
        _tools.Tables.Refresh(sheet, grid.Anchor, selected);
        _tools.Pivots.Sync(sheet, grid.Anchor, selected);
        _tools.PivotCharts.Refresh();
        _tools.ArrayFormulas.Sync(sheet, grid.Anchor, selected);
        _tools.DataTables.Sync(sheet, grid.Anchor, selected);
        _tools.Scenarios.Sync(sheet);
        _tools.Sparklines.Sync(sheet, grid.Anchor, selected);
        _tools.Protection.Refresh();
        _tools.Notes.Refresh(sheet, grid.Anchor);
        _tools.Comments.Refresh(sheet, grid.Anchor);
        _tools.Audit.RefreshSelection();
        _tools.Outline.Refresh();
        string location = grid.HasMultipleAreas ? $"{grid.AddressCaption(grid.Anchor)}  ·  {selection.Areas.Length:N0} 个区域" : DisplayRangeAddress(selected);
        SetStatus($"{sheet.Name}  ·  {location}" + (selection.CellCount > 1 ? $"  ·  {selection.CellCount:N0} 个单元格" : "")
            + (formulaHidden ? "  ·  公式已隐藏" : !cellUnlocked ? "  ·  单元格已锁定" : "")
            + (!formulaHidden && (active?.IsFormula == true || fixedArray is not null) && _workbook is { } currentBook &&
                WorkbookFunctionCompatibility.InspectCell(currentBook, sheet.Id, fixedArray?.Anchor ?? grid.Anchor) is { } unavailable
                ? $"  ·  {unavailable.Name} · {SelectedFunctionStatus(unavailable, reading)}" : "")
            + (stale ? "  ·  原工作簿缓存，需重算" : "")
            + (!stale && reading?.NeedsRecalculation == true ? "  ·  公式结果待重算" : "")
            + (externalStale ? "  ·  外部链接缓存未验证" : "")
            + SpillStatus(spill, spillDestination)
            + (fixedArray is not null ? $"  ·  固定数组 {fixedArray.Range} · 整体编辑" : "")
            + (dataTable is not null ? $"  ·  模拟运算表 {dataTable.Output} · 结果格" : "")
            + (pivot is not null ? $"  ·  透视表 {pivot.Definition.Name} · 只读汇总" : "")
            + (sheet.Notes.ContainsKey(grid.Anchor) ? "  ·  有备注" : ""));
    }

    private static string SpillStatus(WorksheetSpill? spill, bool destination)
    {
        if (spill is null) return "";
        if (destination) return $"  ·  来自 {spill.Anchor} 的溢出值 · 只读";
        if (!spill.IsBlocked) return $"  ·  溢出范围 {spill.Range}";
        string cause = spill.Blockage switch
        {
            WorksheetSpillBlockage.OccupiedCell => "该处已有输入",
            WorksheetSpillBlockage.MergedCell => "该处是合并单元格",
            WorksheetSpillBlockage.Table => "该处属于表格",
            WorksheetSpillBlockage.PivotTable => "该处属于数据透视表",
            WorksheetSpillBlockage.LegacyArray => "该处属于固定数组",
            WorksheetSpillBlockage.DataTable => "该处属于模拟运算表",
            WorksheetSpillBlockage.OtherSpill => "该处已有溢出结果",
            _ => "超出工作表边界"
        };
        return spill.Obstruction is { } address ? $"  ·  溢出 {spill.Range} 受阻于 {address}（{cause}）"
            : $"  ·  {spill.Rows} 行 × {spill.Columns} 列 · {cause}";
    }

    private void SelectionChanged(object? sender, EventArgs e)
    {
        if (_updatingPanes || sender is not CellGrid grid || !ActivatePane(grid)) return;
        UpdateSelection();
        RecordWorkbookViewport();
        _tools.PageBreaks.UpdateCommands();
    }
    private void OpenGridFilter(CellAddress address) => _tools.Filters.OpenAt(address);
    private void InputCell(object? sender, GridCellEdit e)
    {
        if (TryCommitPendingInput()) SetInput(e.Address, e.Text);
    }

    private bool SetInput(CellAddress address, string content, CellValueKind kind = CellValueKind.Auto,
        WorkbookReferenceStyle? referenceStyle = null)
    {
        if (ActiveSheet is not { } sheet || !CanEdit)
            return false;
        var previous = sheet.Cells.GetValueOrDefault(address);
        if (!HasSheetGroup && previous?.RichValue is not null && previous.Input == content) return true;
        bool unchangedFormula = kind == CellValueKind.Auto && previous is { IsFormula: true } &&
            content == PresentFormula(previous.Input, address, referenceStyle);
        if (unchangedFormula && !HasSheetGroup) return true;
        if (kind == CellValueKind.Auto && previous?.Style is { } style &&
            (style.NumberFormatCode == "@" || style.BuiltInNumberFormatId == 49))
            kind = CellValueKind.Text;
        if (unchangedFormula) content = previous!.Input;
        else if (kind == CellValueKind.Auto && content.StartsWith('=') && !CanonicalFormula(content, address, out content, referenceStyle))
        {
            Report?.Invoke("请输入符合当前语言和引用样式的公式。");
            return false;
        }
        if (HasSheetGroup)
        {
            ApplyGroupInput(ImmutableDictionary<CellAddress, WorksheetCellInput>.Empty.Add(address, new(content, kind)));
            UpdateSelection();
            return true;
        }
        if (previous is not null && previous.Input == content && (kind == CellValueKind.Auto || previous.ValueKind == kind))
            return true;
        var cell = CellFromText(sheet, address, previous, content, kind);
        SubmitValidatedInput(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, cell)));
        UpdateSelection();
        return true;
    }

    private void AddressKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        GoToAddress();
        e.Handled = true;
    }

    private void GoToAddress()
    {
        if (_addressBox is null || _grid is not { } grid || ActiveSheet is not { } sheet ||
            _calculation is not { } calculation) return;
        string input = _addressBox.Text;
        if (!TryCommitPendingInput()) return;
        try
        {
            GoToLocation(calculation.LocateWorksheetSelection(sheet.Id, input, grid.Anchor, ReferenceStyle));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            ReportSelectionError(error.Message);
            _addressBox.SelectAll();
        }
    }

    private void GoToLocation(WorksheetLocation result)
    {
        if (result.SheetId != ActiveSheet?.Id) SelectSheet(result.SheetId);
        if (ActiveSheet?.Id != result.SheetId || _grid is not { } destination) return;
        destination.SelectAreas(result.Selection, scroll: true);
        _tools.Address = DisplaySelectionAddress(destination.SelectionSet, destination.Anchor);
        _tools.Navigation.Close();
        FocusCurrentSheet();
    }

    private void Format(string mode)
    {
        if (!TryCommitPendingInput()) return;
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid)
            return;
        var selected = grid.SelectionSet;
        if (selected.CellCount > ExcelSdk.MaximumFormattedCells)
        {
            Report?.Invoke("一次最多可设置 20,000 个单元格的格式。");
            return;
        }
        var existing = sheet.Cells.GetValueOrDefault(grid.Anchor)?.Style ?? new CellStyle();
        try
        {
            if (HasSheetGroup) ApplyGroupCells(selected.CellCount, (_, member) => Plan(member));
            else Execute(Plan(sheet));
        }
        catch (InvalidOperationException error) { Report?.Invoke(error.Message); }
        Activate();

        SetCells Plan(Worksheet member)
        {
            if (mode == "Across" && member.Merges.Any(merge => selected.Intersects(merge.Range)))
                throw new InvalidOperationException($"请先取消「{member.Name}」中的合并单元格，再设置跨列居中。");
            var edits = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
            foreach (var address in selected.Addresses())
            {
                var cell = member.Cells.GetValueOrDefault(address) ?? new Cell("");
                var style = cell.Style ?? new CellStyle();
                if (mode == "ResetAcross" && style.HorizontalAlignment != CellHorizontalAlignment.CenterAcross) continue;
                var updated = mode switch
                {
                    "Bold" => style with { Bold = !existing.Bold },
                    "Fill" => style with { Fill = existing.Fill is null && existing.PatternFill is null ? "#E1EFE3" : null, PatternFill = null },
                    "Across" => style with { HorizontalAlignment = CellHorizontalAlignment.CenterAcross },
                    "ResetAcross" => style with { HorizontalAlignment = CellHorizontalAlignment.General },
                    _ => style with { NumberFormat = Enum.Parse<CellNumberFormat>(mode), NumberFormatCode = null, BuiltInNumberFormatId = null }
                };
                edits[address] = cell with { Style = updated };
            }
            return new(member.Id, edits.ToImmutable());
        }
    }

    private void Clear(object? sender, EventArgs e)
    {
        if (!CanEdit || !TryCommitPendingInput() || _grid is not { } grid || ActiveSheet is not { } sheet)
            return;
        var selection = grid.SelectionSet;
        if (HasSheetGroup)
            ApplyGroupPlan(Session!.Snapshot, targets =>
            {
                ExcelSdk.CheckGroupCellBudget(targets.Sum(member => Math.Min(selection.CellCount, member.Cells.Count)), 1);
                return new SetWorkbookCells([.. targets.Select(Plan)]);
            });
        else
        {
            try { if (Plan(sheet) is { Values.Count: > 0 } command) Execute(command); }
            catch (InvalidOperationException error) { ReportSelectionError(error.Message); }
        }

        SetCells Plan(Worksheet member)
        {
            if (HasSheetGroup && member.Merges.Any(merge => selection.Intersects(merge.Range) && !selection.Contains(merge.Anchor)))
                throw new InvalidOperationException($"请完整选择「{member.Name}」中的合并单元格后再清除。");
            var rows = _calculation?.GetRowVisibility(member.Id) ?? WorksheetRowVisibility.All;
            var columns = _calculation?.GetColumnVisibility(member.Id) ?? WorksheetColumnVisibility.All;
            if (!rows.IsComplete) throw new InvalidOperationException("筛选计算尚未完成，无法清除可见选区。");
            var edits = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
            if (selection.CellCount < member.Cells.Count)
            {
                foreach (var address in selection.Addresses())
                    if (rows.IsVisible(address.Row) && columns.IsVisible(address.Column) && member.Cells.TryGetValue(address, out var cell))
                        ClearCell(address, cell);
            }
            else
            {
                foreach (var (address, cell) in member.Cells)
                    if (selection.Contains(address) && rows.IsVisible(address.Row) && columns.IsVisible(address.Column))
                        ClearCell(address, cell);
            }
            return new(member.Id, edits.ToImmutable());

            void ClearCell(CellAddress address, Cell cell)
            {
                if (member.MergeAt(address) is not { } merge || merge.Anchor == address)
                    edits[address] = cell.Style is null ? null : new Cell("", Style: cell.Style);
            }
        }
    }

    private void Copy(object? sender, EventArgs e)
        => CopySelection();

    private bool CopySelection()
    {
        if (!RequireSingleWorksheet() || !RequireSingleArea() || !TryCommitPendingInput()) return false;
        if (_grid is not { } grid || ActiveSheet is not { } sheet || _calculation is not { } calculation) return false;
        try
        {
            var source = ExcelSdk.CopyCells(sheet, grid.Selection, calculation);
            CopyToSystemClipboard(source, sheet, calculation);
            CancelCut(anyOwner: true);
            _tools.PasteSpecial.Close();
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ImagePasteError(error);
            return false;
        }
    }

    private async void Paste(object? sender, EventArgs e) => await PasteAsync();

    private async Task PasteAsync()
    {
        if (_reviewingClipboard || _pastingImages || !CanEdit || _grid is not { } grid || Session is not { } session) return;
        if (!RequireSingleArea()) return;
        try
        {
            if (!TryCommitPendingInput()) return;
            if (ActiveSheet is not { } sheet || Clipboard.GetDataObject() is not { } data) return;
            if (await TryPasteCutAsync(data, grid, sheet, session)) return;
            if (WorksClipboardHost.ReadChart(data) is { } chart)
            {
                if (RequireSingleWorksheet())
                    await ReviewChartPasteAsync(ExcelSdk.PreviewPasteChart(session.Snapshot, sheet.Id, grid.Anchor, chart), session, grid);
                return;
            }
            if (WorksClipboardHost.ReadShape(data) is { } shape)
            {
                if (RequireSingleWorksheet())
                    await ReviewShapePasteAsync(ExcelSdk.PreviewPasteShape(session.Snapshot, sheet.Id, grid.Anchor, shape), session, grid);
                return;
            }
            if (HasSheetGroup)
            {
                if (ReadWorksheetClipboard(data) is { } groupedCells)
                    PasteWorksheetCells(grid, sheet, session.Snapshot, groupedCells, default);
                else if (data.GetData(DataFormats.UnicodeText) is string { Length: > 0 } groupedText)
                    PasteText(grid, sheet, groupedText);
                else RequireSingleWorksheet();
                return;
            }
            var destination = grid.Anchor;
            if (ReadWorksheetClipboard(data) is { } cells)
                PasteWorksheetCells(grid, sheet, session.Snapshot, cells, default);
            else if (WorksClipboardHost.ReadTable(data) is { } table)
                await ReviewWorksheetPasteAsync(ExcelSdk.PreviewPasteTable(session.Snapshot, sheet.Id, destination, table), session, grid, "粘贴表格");
            else if (WorksClipboardHost.ReadRichText(data, nativeClipboard: true) is { } rich)
                await ReviewWorksheetPasteAsync(ExcelSdk.PreviewPasteRich(session.Snapshot, sheet.Id, destination, rich), session, grid, "粘贴到工作表");
            else if (WorksClipboardHost.ReadImages(data, preferPlainText: true) is { } input)
            {
                if (sheet.Protection is not null) throw new InvalidOperationException("受保护的工作表不能插入图片。");
                await PasteImagesAsync(input, destination);
            }
            else if (data.GetData(DataFormats.UnicodeText) is string { Length: > 0 } text) PasteText(grid, sheet, text);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
    }

    private async Task ReviewChartPasteAsync(WorksheetChartPastePreview preview, DocumentSession session, CellGrid grid)
    {
        _reviewingClipboard = true;
        try
        {
            string summary = $"将图表插入「{preview.Sheet.Name}」的 {preview.Destination}，并创建工作表「{preview.DataSheetName}」供编辑数据。";
            var formatting = await WorksClipboardHost.ConfirmAsync("粘贴图表", summary, preview.Notices, preview.Chart);
            if (formatting is not { } choice) return;
            if (!CanEdit || !ReferenceEquals(Session, session) || !ReferenceEquals(_grid, grid) ||
                ActiveSheet?.Id != preview.SheetId || grid.Anchor != preview.Destination)
                throw new InvalidOperationException("粘贴位置已更改。请选择目标单元格后重试。");
            if (session.Execute(EditCommand.Create(preview.Snapshot, preview.ToEdit(choice, acceptChanges: true), "Desktop")).Changed)
            {
                _tools.Charts.Select(preview.ChartId);
                SetStatus($"已粘贴可编辑图表 · 数据工作表：{preview.DataSheetName}");
            }
        }
        finally { _reviewingClipboard = false; }
    }

    private async Task ReviewWorksheetPasteAsync(WorksheetTablePastePreview preview, DocumentSession session, CellGrid grid, string title,
        bool drop = false)
    {
        int rows = preview.Range.Bottom - preview.Range.Top + 1, columns = preview.Range.Right - preview.Range.Left + 1;
        string summary = $"粘贴到「{preview.Sheet.Name}」的 {preview.Range}，共 {rows} 行 × {columns} 列。";
        if (preview.OverwrittenCells > 0) summary += $" 将覆盖 {preview.OverwrittenCells} 个已有内容的单元格。";
        _reviewingClipboard = true;
        try
        {
            var formatting = await WorksClipboardHost.ConfirmAsync(title, summary, preview.Notices);
            if (formatting is not { } choice) return;
            if (!CanEdit || !ReferenceEquals(Session, session) || !ReferenceEquals(_grid, grid) ||
                ActiveSheet?.Id != preview.SheetId || !drop && grid.Anchor != preview.Range.Start)
                throw new InvalidOperationException("粘贴位置已更改。请选择目标单元格后重试。");
            SubmitValidatedInput(preview.ToEdit(choice, acceptChanges: true), () =>
            {
                grid.Select(preview.Range.Start, preview.Range.End, scroll: false);
                SetStatus($"已粘贴到工作表 · {preview.Range}");
            }, preview.Snapshot);
        }
        finally { _reviewingClipboard = false; }
    }

    private void PasteText(CellGrid grid, Worksheet sheet, string text)
    {
        if (text.Length == 0)
            return;
        if (text.Length > 4_000_000)
        {
            Report?.Invoke("剪贴板内容超出当前粘贴容量。");
            return;
        }
        try
        {
            var edits = ImmutableDictionary.CreateBuilder<CellAddress, WorksheetCellInput>();
            int bottom = grid.Anchor.Row, right = grid.Anchor.Column;
            var visibility = _calculation?.GetRowVisibility(sheet.Id) ?? WorksheetRowVisibility.All;
            var columns = _calculation?.GetColumnVisibility(sheet.Id) ?? WorksheetColumnVisibility.All;
            int top = visibility.CountBefore(grid.Anchor.Row), rows = visibility.CountBefore(CellAddress.RowCount);
            int left = columns.CountBefore(grid.Anchor.Column), columnCount = columns.CountBefore(CellAddress.ColumnCount);
            foreach (var (row, column, value) in DelimitedText.Read(text, '\t'))
            {
                if (top + row >= rows || left + column >= columnCount || !visibility.IsComplete)
                    throw new InvalidDataException("粘贴超出可见行列的范围。");
                var address = new CellAddress(visibility.RowAt(top + row), columns.ColumnAt(left + column));
                if (!address.IsValid || edits.Count >= 20_000)
                    throw new InvalidDataException("粘贴超出工作表边界或 20,000 个单元格限制。");
                var kind = value.StartsWith('=') ? CellValueKind.Text : CellValueKind.Auto;
                edits[address] = new(value, kind);
                bottom = Math.Max(bottom, address.Row);
                right = Math.Max(right, address.Column);
            }
            var anchor = grid.Anchor;
            if (HasSheetGroup) ApplyGroupInput(edits.ToImmutable(), SelectPaste);
            else SubmitValidatedInput(new SetCells(sheet.Id, edits.ToImmutableDictionary(item => item.Key, item =>
                CellFromText(sheet, item.Key, sheet.Cells.GetValueOrDefault(item.Key), item.Value.Text, item.Value.Kind))), SelectPaste);

            void SelectPaste() => grid.Select(anchor, new CellAddress(bottom, right), scroll: false);
        }
        catch (InvalidDataException error) { Report?.Invoke(error.Message); }
    }

    public override void Dispose()
    {
        _tools.DataCards.Close();
        _tools.Embedded.Close();
        ObserveFunctionSession(null);
        _customFunctions = null;
        CancelCut();
        _tools.Cleanup.Dispose();
        _tools.Sort.Dispose();
        _dimensionRequests.Dispose();
        UnbindFormulaBox();
        CancelSelectionSummary();
        _tools.Navigation.Close();
        StopObservingWorksheetTabs();
        if (_searchPane is not null) _searchPane.PreviewKeyDown -= SearchKeyDown;
        _tools.Search.Dispose();
        _tools.PasteSpecial.Close();
        _tools.Protection.Close();
        _tools.Audit.Dispose();
        _tools.ExternalLinks.Dispose();
        _tools.DataConnections.Dispose();
        _tools.DataModel.Close();
        _tools.GoalSeek.Dispose();
        _tools.Scenarios.Dispose();
        _tools.Charts.Close();
        _tools.Calculation.Dispose();
        _tools.Validation.Dispose();
        _tools.Filters.Dispose();
        UnbindPaneParts();
        UnbindChartSheetParts();
        ClearDrawingViews();
        _workbook = null;
        _calculation = null;
        _views.Clear();
        _tools.Sheets.Clear();
        base.Dispose();
    }

    private sealed partial class SheetTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private string _address = "A1", _formula = "", _toolbar = "Home";
        private int _barMode;
        public Dock FormulaOptionsDock => _barMode == 0 ? Dock.Right : Dock.Bottom;
        public Thickness FormulaOptionsMargin => _barMode == 0 ? new(0) : new(0, 5, 0, 0);
        public Visibility FormulaDetails => UiState.Visible(_barMode < 2);
        public double AddressWidth => _barMode < 2 ? 92 : 64;
        public double RibbonTabWidth => _barMode < 2 ? 58 : 40;

        internal void UpdateBarWidth(double width)
        {
            int mode = width < 500 ? 2 : width < 746 ? 1 : 0;
            if (mode == _barMode) return;
            _barMode = mode;
            Notify(nameof(FormulaOptionsDock));
            Notify(nameof(FormulaOptionsMargin));
            Notify(nameof(FormulaDetails));
            Notify(nameof(AddressWidth));
            Notify(nameof(RibbonTabWidth));
        }

        private bool _freezeOpen, _structureOpen, _formatToolsOpen, _mergeToolsOpen;
        private string _freezeStatus = "未冻结";
        private string _rowHeightText = "", _columnWidthText = "", _moveBeforeRow = "", _moveBeforeColumn = "";
        private (Guid Sheet, int Row, double? Height) _rowHeight;
        private (Guid Sheet, int Column, double? Width) _columnWidth;

        internal SheetTools(ExcelEditor owner)
        {
            _owner = owner;
            FormulaDiagnostic = new(owner);
            Search = new(owner);
            Navigation = new(owner);
            Management = new(owner);
            GroupAllCommand = new(owner.GroupAllWorksheets, () => Sheets.Count > 1 && GroupCount < Sheets.Count);
            UngroupCommand = new(owner.UngroupWorksheets, () => owner.HasSheetGroup);
            FillAcrossCommand = new(() => owner.ApplyAcrossWorksheets((WorksheetCellPasteMode)AcrossModeIndex),
                () => owner.CanEdit && owner.HasGridGroup && owner.ActiveSheet is not null && owner._grid is not null);
            FindCommand = new(owner.Find, () => owner.ActiveSheet is not null);
            ToolbarCommand = new(value =>
            {
                if (value is not ("Home" or "Insert" or "Page" or "Data" or "Formula" or "Review" or "View") || !Set(ref _toolbar, (string)value)) return;
                (owner.GetTemplateChild("PART_RibbonScroll") as ScrollViewer)?.ScrollToHorizontalOffset(0);
                Notify(nameof(HomeCurrent)); Notify(nameof(HomeTools)); Notify(nameof(InsertCurrent)); Notify(nameof(InsertTools));
                Notify(nameof(PageCurrent)); Notify(nameof(PageTools)); Notify(nameof(DataCurrent)); Notify(nameof(DataTools));
                Notify(nameof(FormulaCurrent)); Notify(nameof(FormulaTools)); Notify(nameof(ReviewCurrent)); Notify(nameof(ReviewTools));
                Notify(nameof(ViewCurrent)); Notify(nameof(ViewTools)); Notify(nameof(SplitOptionsVisibility));
            });
            PasteSpecial = new PasteTools(owner);
            RangeFill = new RangeFillTools(owner);
            Validation = new ValidationTools(owner);
            Sort = new SortTools(owner);
            Filters = new FilterTools(owner);
            Conditions = new ConditionalTools(owner);
            Tables = new TableTools(owner);
            Pivots = new PivotTools(owner);
            PivotCharts = new PivotChartTools(owner);
            Slicers = new SlicerTools(owner);
            Print = new PrintTools(owner);
            PageBreaks = new PageBreakTools(owner);
            Protection = new ProtectionTools(owner);
            Cleanup = new CleanupTools(owner);
            Charts = new ChartTools(owner);
            Notes = new NoteTools(owner);
            Comments = new CommentTools(owner);
            Audit = new FormulaAuditTools(owner);
            ExternalLinks = new ExternalLinkTools(owner);
            DataConnections = new DataConnectionTools(owner);
            DataModel = new DataModelTools(owner);
            Outline = new OutlineTools(owner);
            GoalSeek = new GoalSeekTools(owner);
            Calculation = new WorkbookCalculationTools(owner);
            ArrayFormulas = new ArrayFormulaTools(owner);
            DataTables = new DataTableTools(owner);
            Scenarios = new ScenarioTools(owner);
            Sparklines = new SparklineTools(owner);
            Drawings = new DrawingTools(owner);
            NumberFormats = new NumberFormatTools(owner);
            Alignment = new AlignmentTools(owner);
            Decoration = new DecorationTools(owner);
            FontStyles = new FontStyleTools(owner);
            RichCells = new CellRichTextTools(owner);
            DataCards = new(owner);
            Embedded = new(owner);
            Names = new DefinedNameTools(owner, () => { SortOpen = false; Validation.Close(); Conditions.Close(); Filters.Close(); Tables.Close(); Pivots.Close(); Print.Close(); Cleanup.Close(); Charts.Close(); CloseAnnotations(); Audit.Close(); Outline.Close(); GoalSeek.Close(); ArrayFormulas.Close(); Sparklines.Close(); });
            AddSheetCommand = new(owner.AddSheet, () => owner.CanEditStructure && owner._workbook?.Sheets.Length < WorksheetManagement.MaximumSheets);
            FillCommand = new(value => { if (value is string direction) owner.Fill(direction); }, _ => owner.CanEdit);
            CopyCommand = new(() => { owner.CopySelection(); }, () => !owner.HasSheetGroup && owner._grid is not null && owner.ActiveSheet is not null);
            CutCommand = new(() => owner.Cut(null, EventArgs.Empty), () => owner.CanEdit && !owner.HasSheetGroup && owner._grid is not null && owner.ActiveSheet is not null);
            PasteCommand = new(() => _ = owner.PasteAsync(), () => owner.CanEdit && owner._grid is not null);
            EditCommand = new(owner.CommitPendingInput, () => owner.CanEdit);
            FormatCommand = new(value => { if (value is string mode) owner.Format(mode); }, _ => owner.CanEdit);
            ToggleFormatTools = new(() => FormatToolsOpen = !FormatToolsOpen);
            SetCalendar = new(value => { if (value is string mode) owner.ChangeDateSystem(mode); }, _ => owner.CanEdit);
            ToggleMergeTools = new(() => MergeToolsOpen = !MergeToolsOpen, () => owner.CanEdit);
            EditMergeCommand = new(value => { if (value is string mode) owner.EditMerges(mode); }, _ => owner.CanEdit);
            ToggleFreezeCommand = new(() => FreezeOpen = !FreezeOpen, () => owner.CanEdit);
            InitializeSplitCommands();
            GoToAddressCommand = new(owner.GoToAddress);
            FreezeCommand = new(value => { if (value is string command) owner.FreezeSheet(command); }, _ => owner.CanEdit);
            ToggleStructureCommand = new(() => StructureOpen = !StructureOpen, () => owner.CanEdit);
            StructureCommand = new(value => { if (value is string operation) owner.EditStructure(operation); }, _ => owner.CanEdit);
            AxisVisibilityCommand = new(value => { if (value is string operation) owner.EditAxisVisibility(operation); },
                value => (value is "HideRows" or "ShowRows" or "HideColumns" or "ShowColumns") && owner.CanEdit &&
                    owner.ActiveSheet is { IsChartSheet: false, Protection: null or { AllowFormatting: true } });
            ApplyRowHeightCommand = new(owner.ApplyRowHeight, () => owner.CanEdit &&
                (owner.ActiveSheet?.Protection is null or { AllowFormatting: true }));
            ApplyColumnWidthCommand = new(owner.ApplyColumnWidth, () => owner.CanEdit &&
                (owner.ActiveSheet?.Protection is null or { AllowFormatting: true }));
        }

        public ObservableCollection<SheetTab> Sheets { get; } = [];
        public int FormulaLocaleIndex
        {
            get => (int)_owner.FormulaLocale;
            set
            {
                if (value is >= 0 and <= 2)
                    _owner.FormulaLocale = (WorksheetFormulaLocale)value;
            }
        }

        internal void RefreshFormulaLocale() => Notify(nameof(FormulaLocaleIndex));

        public int ReferenceStyleIndex
        {
            get => (int)_owner.ReferenceStyle;
            set
            {
                if (value is 0 or 1) _owner.ChangeReferenceStyle((WorkbookReferenceStyle)value);
            }
        }
        public bool CanChangeReferenceStyle => _owner.CanEdit;
        internal void RefreshReferenceStyle()
        {
            Notify(nameof(ReferenceStyleIndex));
            Notify(nameof(CanChangeReferenceStyle));
        }
        public DefinedNameTools Names { get; }
        public ValidationTools Validation { get; }
        public FilterTools Filters { get; }
        public ConditionalTools Conditions { get; }
        public TableTools Tables { get; }
        public PasteTools PasteSpecial { get; }
        public RangeFillTools RangeFill { get; }
        public PivotTools Pivots { get; }
        public SlicerTools Slicers { get; }
        public PrintTools Print { get; }
        public PageBreakTools PageBreaks { get; }
        public ProtectionTools Protection { get; }
        public CleanupTools Cleanup { get; }
        public ChartTools Charts { get; }
        public PivotChartTools PivotCharts { get; }
        public NoteTools Notes { get; }
        public CommentTools Comments { get; }
        public FormulaAuditTools Audit { get; }
        public ExternalLinkTools ExternalLinks { get; }
        public DataConnectionTools DataConnections { get; }
        public DataModelTools DataModel { get; }
        public OutlineTools Outline { get; }
        public GoalSeekTools GoalSeek { get; }
        public SolverTools Solver => GoalSeek.Solver;
        public AnalysisTools Analysis => GoalSeek.Analysis;
        public WorkbookCalculationTools Calculation { get; }
        public ArrayFormulaTools ArrayFormulas { get; }
        public DataTableTools DataTables { get; }
        public ScenarioTools Scenarios { get; }
        public SparklineTools Sparklines { get; }
        public DrawingTools Drawings { get; }
        public NumberFormatTools NumberFormats { get; }
        public AlignmentTools Alignment { get; }
        public DecorationTools Decoration { get; }
        public FontStyleTools FontStyles { get; }
        public CellRichTextTools RichCells { get; }
        public DataCardTools DataCards { get; }
        public EmbeddedTools Embedded { get; }
        public SortTools Sort { get; }
        public WorksCommand AddSheetCommand { get; }
        public ManagementTools Management { get; }
        public NavigationTools Navigation { get; }
        public WorksCommand PasteCommand { get; }
        public WorksCommand CopyCommand { get; }
        public WorksCommand CutCommand { get; }
        public WorksCommand FillCommand { get; }
        public WorksCommand EditCommand { get; }
        public WorksCommand GoToAddressCommand { get; }
        public WorksCommand FormatCommand { get; }
        public WorksCommand ToggleFormatTools { get; }
        public WorksCommand SetCalendar { get; }
        public WorksCommand ToggleMergeTools { get; }
        public WorksCommand EditMergeCommand { get; }
        public WorksCommand FindCommand { get; }
        public SearchTools Search { get; }
        public WorksCommand ToolbarCommand { get; }
        public bool HomeCurrent => _toolbar == "Home";
        public bool InsertCurrent => _toolbar == "Insert";
        public bool PageCurrent => _toolbar == "Page";
        public bool DataCurrent => _toolbar == "Data";
        public bool FormulaCurrent => _toolbar == "Formula";
        public bool ReviewCurrent => _toolbar == "Review";
        public Visibility HomeTools => UiState.Visible(HomeCurrent);
        public Visibility InsertTools => UiState.Visible(InsertCurrent);
        public Visibility PageTools => UiState.Visible(PageCurrent);
        public Visibility DataTools => UiState.Visible(DataCurrent);
        public Visibility FormulaTools => UiState.Visible(FormulaCurrent);
        public Visibility ReviewTools => UiState.Visible(ReviewCurrent);
        public WorksCommand ToggleFreezeCommand { get; }
        public WorksCommand FreezeCommand { get; }
        public WorksCommand ToggleStructureCommand { get; }
        public WorksCommand AxisVisibilityCommand { get; }
        public WorksCommand StructureCommand { get; }
        public WorksCommand ApplyRowHeightCommand { get; }
        public WorksCommand ApplyColumnWidthCommand { get; }
        public string RowHeightText { get => _rowHeightText; set => Set(ref _rowHeightText, value); }
        public string ColumnWidthText { get => _columnWidthText; set => Set(ref _columnWidthText, value); }
        public string MoveBeforeRow { get => _moveBeforeRow; set => Set(ref _moveBeforeRow, value); }
        public string MoveBeforeColumn { get => _moveBeforeColumn; set => Set(ref _moveBeforeColumn, value); }
        public string Address { get => _address; set => Set(ref _address, value); }
        public string Formula { get => _formula; set => Set(ref _formula, value); }
        internal bool SortOpen { get => Sort.IsOpen; set => Sort.IsOpen = value; }

        public bool FreezeOpen
        {
            get => _freezeOpen;
            set { if (Set(ref _freezeOpen, value)) Notify(nameof(FreezeVisibility)); }
        }
        public Visibility FreezeVisibility => UiState.Visible(FreezeOpen);
        public string FreezeStatus { get => _freezeStatus; set => Set(ref _freezeStatus, value); }
        public bool StructureOpen
        {
            get => _structureOpen;
            set { if (Set(ref _structureOpen, value)) Notify(nameof(StructureVisibility)); }
        }
        public Visibility StructureVisibility => UiState.Visible(StructureOpen);
        public bool FormatToolsOpen
        {
            get => _formatToolsOpen;
            set
            {
                if (!Set(ref _formatToolsOpen, value)) return;
                if (!value) NumberFormats.Close();
                Notify(nameof(FormatToolsVisibility));
            }
        }
        public Visibility FormatToolsVisibility => UiState.Visible(FormatToolsOpen);
        public bool MergeToolsOpen
        {
            get => _mergeToolsOpen;
            set { if (Set(ref _mergeToolsOpen, value)) Notify(nameof(MergeToolsVisibility)); }
        }
        public Visibility MergeToolsVisibility => UiState.Visible(MergeToolsOpen);
        public bool Calendar1904 => _owner._workbook?.DateSystem == WorkbookDateSystem.Excel1904;
        public bool Calendar1900 => !Calendar1904;

        internal void RefreshCommands()
        {
            FindCommand.Requery(); Search.Refresh();
            GroupAllCommand.Requery(); UngroupCommand.Requery(); FillAcrossCommand.Requery();
            AddSheetCommand.Requery(); EditCommand.Requery(); PasteCommand.Requery(); FormatCommand.Requery(); SetCalendar.Requery();
            CopyCommand.Requery(); CutCommand.Requery();
            PasteSpecial.Requery();
            RangeFill.Requery();
            Decoration.Toggle.Requery();
            FontStyles.Toggle.Requery();
            ToggleMergeTools.Requery(); EditMergeCommand.Requery();
            FillCommand.Requery();
            Sort.RefreshSnapshot();
            ToggleFreezeCommand.Requery(); FreezeCommand.Requery();
            ToggleStructureCommand.Requery(); StructureCommand.Requery(); AxisVisibilityCommand.Requery();
            ApplyRowHeightCommand.Requery(); ApplyColumnWidthCommand.Requery();
            Names.UpdateCommands();
            Validation.UpdateCommands();
            Conditions.UpdateCommands();
            Tables.RefreshCommands();
            Pivots.Requery();
            GoalSeek.Requery();
            Calculation.Refresh();
            DataTables.Refresh();
            Scenarios.Refresh();
            ArrayFormulas.Refresh();
            Sparklines.Refresh();
            Slicers.Toggle.Requery();
            Filters.UpdateCommands();
            Print.UpdateCommands();
            Protection.Refresh();
            Cleanup.UpdateCommands();
            Charts.UpdateCommands();
            Notes.RefreshCommands();
            Comments.RefreshCommands();
            Outline.Refresh();
        }

        internal void CloseAnnotations()
        {
            Notes.Close();
            Comments.Close();
            Embedded.Close();
        }

        internal void RefreshRowHeight(Worksheet sheet, int row)
        {
            double? height = sheet.RowHeights.TryGetValue(row, out double current) ? current : null;
            var state = (sheet.Id, row, height);
            if (state == _rowHeight) return;
            _rowHeight = state;
            RowHeightText = height?.ToString("G", CultureInfo.CurrentCulture) ?? "";
        }

        internal void RefreshColumnWidth(Worksheet sheet, int column)
        {
            double? width = sheet.ColumnWidths.TryGetValue(column, out double current) ? current : null;
            var state = (sheet.Id, column, width);
            if (state == _columnWidth) return;
            _columnWidth = state;
            ColumnWidthText = width?.ToString("G", CultureInfo.CurrentCulture) ?? "";
        }

        internal void RefreshSheets(ImmutableArray<Worksheet> sheets, Guid selected)
        {
            var visible = sheets.Where(sheet => sheet.IsVisible).ToArray();
            if (!Sheets.Select(tab => tab.Id).SequenceEqual(visible.Select(sheet => sheet.Id)))
            {
                Sheets.Clear();
                foreach (var sheet in visible)
                    Sheets.Add(new SheetTab(sheet.Id, sheet.Name, () => _owner.ClickSheetTab(sheet.Id)));
            }
            for (int i = 0; i < Sheets.Count; i++)
            {
                var tab = Sheets[i];
                tab.Refresh(visible[i], selected, _owner.HasSheetGroup && _owner._tabSelection!.SelectedSheetIds.Contains(tab.Id));
            }
            RefreshGroup();
            var sheetModel = sheets.FirstOrDefault(sheet => sheet.Id == selected);
            Management.Refresh(sheets, selected);
            FreezeStatus = sheetModel is not null && _owner.WorksheetView(sheetModel).FrozenPane is { IsActive: true } pane
                ? $"已冻结 {pane.Rows} 行 · {pane.Columns} 列" : "未冻结";
            Notify(nameof(Calendar1900));
            Notify(nameof(Calendar1904));
            RefreshCommands();
        }
    }

    private sealed class SheetTab(Guid id, string name, Action select) : Bindable
    {
        private bool _current;
        private bool _grouped;
        private bool _chartSheet;
        private string _name = name;
        private string? _tabColor;
        private Brush? _accent;
        public Guid Id { get; } = id;
        public string Name { get => _name; set => Set(ref _name, value); }
        public WorksCommand SelectCommand { get; } = new(select);
        public bool IsCurrent { get => _current; set => Set(ref _current, value); }
        public Visibility GroupTintVisibility => UiState.Visible(_grouped && !_current);
        public Visibility ChartIconVisibility => UiState.Visible(_chartSheet);
        public string AccessibleLabel => Name + (_chartSheet ? "，图表工作表" : "") + (_grouped ? "，组内工作表" : "");
        public Brush? Accent => _accent;

        internal void Refresh(Worksheet sheet, Guid selected, bool grouped)
        {
            bool nameChanged = Name != sheet.Name;
            bool kindChanged = _chartSheet != sheet.IsChartSheet;
            bool changed = _grouped != grouped || _current != (Id == selected);
            Name = sheet.Name;
            IsCurrent = Id == selected;
            _grouped = grouped;
            _chartSheet = sheet.IsChartSheet;
            if (changed) Notify(nameof(GroupTintVisibility));
            if (kindChanged) Notify(nameof(ChartIconVisibility));
            if (changed || nameChanged || kindChanged) Notify(nameof(AccessibleLabel));
            if (_tabColor == sheet.TabColor) return;
            _tabColor = sheet.TabColor;
            _accent = _tabColor is { } color ? UiState.Brush(color) : null;
            Notify(nameof(Accent));
        }
    }
}
