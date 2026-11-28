using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor : DocumentPane
{
    private readonly SheetTools _tools;
    private readonly Dictionary<Guid, SheetViewState> _views = [];
    private CellGrid? _grid;
    private TextBox? _formulaBox;
    private TextBox? _addressBox;
    private TextBox? _searchBox;
    private PasswordBox? _protectionPassword;
    private WorkbookDocument? _workbook;
    private WorkbookCalculation? _calculation;
    private Guid _selectedSheet;
    private bool _formulaDirty;
    private bool _reviewingClipboard;
    private CancellationTokenSource? _searchCancellation;

    static ExcelEditor() => DefaultStyleKeyProperty.OverrideMetadata(typeof(ExcelEditor), new FrameworkPropertyMetadata(typeof(ExcelEditor)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SheetTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SortKeyRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SheetTab))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DefinedNameTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DefinedNameRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ValidationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(TableTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PivotTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FilterTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FilterDateChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FilterVisualChoice))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AdvancedFilterTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PrintTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PageBandTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConditionalRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ProtectionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CleanupTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ChartTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NoteTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NoteLocation))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WorksheetCleanupCell))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FormulaAuditTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ExternalLinkTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DataConnectionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FormulaAuditRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OutlineTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(GoalSeekTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ArrayFormulaTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SparklineTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DrawingTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DrawingEntry))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OutlineRow))]
    public ExcelEditor() : base(DocumentKind.Workbook)
    {
        _tools = new SheetTools(this);
        TemplateState = _tools;
    }

    public override void OnApplyTemplate()
    {
        if (_protectionPassword is not null) _protectionPassword.Password = "";
        if (_grid is not null)
        {
            _grid.FormulaPresenter = null;
            _grid.DrawingPicker = null;
            _grid.ViewportChanged -= ChartViewportChanged;
            _grid.ViewportChanged -= RefreshNoteMarkers;
            _grid.Selected -= SelectionChanged;
            _grid.CellEdited -= InputCell;
            _grid.CopyRequested -= Copy;
            _grid.CutRequested -= Cut;
            _grid.PasteRequested -= Paste;
            _grid.DragOver -= PictureDragOver;
            _grid.Drop -= PictureDrop;
            _grid.ClearRequested -= Clear;
            _grid.FilterRequested -= OpenGridFilter;
        }
        if (_formulaBox is not null)
        {
            _formulaBox.KeyDown -= FormulaKey;
            _formulaBox.TextChanged -= FormulaChanged;
        }
        if (_addressBox is not null)
            _addressBox.KeyDown -= AddressKey;
        _chartOverlay?.Children.Clear();
        _chartViews.Clear();
        ClearDrawingViews();
        if (_noteMarkers is not null) _noteMarkers.Grid = null;
        base.OnApplyTemplate();
        _grid = GetTemplateChild("PART_SheetGrid") as CellGrid;
        _chartOverlay = GetTemplateChild("PART_ChartOverlay") as Canvas;
        _noteMarkers = GetTemplateChild("PART_NoteMarkers") as WorksheetNoteMarkers;
        if (_noteMarkers is not null) _noteMarkers.Grid = _grid;
        _formulaBox = GetTemplateChild("PART_Formula") as TextBox;
        _addressBox = GetTemplateChild("PART_Address") as TextBox;
        _searchBox = GetTemplateChild("PART_SheetSearch") as TextBox;
        _protectionPassword = GetTemplateChild("PART_ProtectionPassword") as PasswordBox;
        if (_grid is not null)
        {
            _grid.FormulaPresenter = PresentFormula;
            _grid.DrawingPicker = HitWorksheetDrawing;
            _grid.ViewportChanged += ChartViewportChanged;
            _grid.ViewportChanged += RefreshNoteMarkers;
            _grid.Selected += SelectionChanged;
            _grid.CellEdited += InputCell;
            _grid.CopyRequested += Copy;
            _grid.CutRequested += Cut;
            _grid.PasteRequested += Paste;
            _grid.DragOver += PictureDragOver;
            _grid.Drop += PictureDrop;
            _grid.ClearRequested += Clear;
            _grid.FilterRequested += OpenGridFilter;
        }
        if (_formulaBox is not null)
        {
            _formulaBox.KeyDown += FormulaKey;
            _formulaBox.TextChanged += FormulaChanged;
        }
        if (_addressBox is not null)
            _addressBox.KeyDown += AddressKey;
        BindGrid(resetView: true);
        _tools.Cleanup.UpdateCommands();
        _tools.Charts.Refresh();
        _tools.Drawings.Refresh();
        _tools.Notes.RefreshCommands();
        _tools.Audit.RefreshSelection();
        _tools.ExternalLinks.Requery();
        _tools.Outline.Refresh();
    }

    protected override void Refresh(DocumentSnapshot snapshot)
    {
        if (snapshot.Document is not WorkbookDocument book)
            return;
        if (!ReferenceEquals(_workbook, book)) CancelSearch();
        _workbook = book;
        _calculation = _calculation?.WithDocument(book) ?? new WorkbookCalculation(book);
        bool reset = !book.Sheets.Any(view => view.Id == _selectedSheet);
        if (reset)
            _selectedSheet = book.Sheets[0].Id;
        BindGrid(reset);
        _tools.Validation.RefreshRevision(snapshot);
        _tools.RefreshSheets(book.Sheets, _selectedSheet);
        _tools.Names.Refresh();
        _tools.Conditions.Refresh();
        _tools.Filters.Refresh();
        _tools.Print.Refresh();
        _tools.Cleanup.Refresh(snapshot);
        _tools.GoalSeek.Refresh(snapshot);
        _tools.ArrayFormulas.Refresh();
        _tools.Sparklines.Refresh();
        _tools.Charts.Refresh();
        _tools.Drawings.Refresh();
        _tools.ExternalLinks.UpdateWorkbook();
        _tools.DataConnections.UpdateWorkbook(snapshot);
    }

    protected override void SessionChanged()
    {
        CancelSearch();
        _tools.Protection.Close();
        _tools.Cleanup.Close();
        _tools.GoalSeek.Close();
        _tools.ArrayFormulas.Close();
        _tools.Sparklines.Close();
        _tools.Charts.ResetSheet();
        _tools.Drawings.Reset();
        _tools.Notes.ResetSheet();
        _tools.Audit.Reset();
        _tools.ExternalLinks.Close();
        _tools.DataConnections.Close();
        _tools.Validation.ResetValidationCircles();
        _tools.Filters.Close();
        _tools.Validation.DismissReview(restoreFocus: false);
        _calculation = null;
        _tools.RefreshCommands();
    }

    protected override void OnZoomChanged()
    {
        if (_grid is not null)
            _grid.Zoom = Zoom;
    }

    public override void Activate() => _grid?.Focus();
    public override void Find()
    {
        _tools.SearchVisible = true;
        _searchBox?.Focus();
        _searchBox?.SelectAll();
    }

    public override void CommitPendingInput()
    {
        _grid?.CommitEditor();
        if (_formulaDirty && _formulaBox is not null && _grid is not null)
            SetInput(_grid.Anchor, _formulaBox.Text);
        _formulaDirty = false;
    }

    private Worksheet? ActiveSheet => _workbook?.Sheets.FirstOrDefault(sheet => sheet.Id == _selectedSheet);
    private bool CanEdit => Session is { IsReadOnly: false };
    private bool CanEditStructure => CanEdit && _workbook?.Protection?.LockStructure != true;

    private void BindGrid(bool resetView)
    {
        _localizedFormulas.Clear();
        if (_grid is null)
            return;
        _grid.Zoom = Zoom;
        _grid.ShowFormulas = ShowFormulas;
        _grid.SetSheet(ActiveSheet, _calculation, !CanEdit);
        if (resetView)
            _grid.Restore(_views.GetValueOrDefault(_selectedSheet));
        if (_formulaBox is not null)
            _formulaBox.IsReadOnly = !CanEdit;
        UpdateSelection();
    }

    private void SelectSheet(Guid sheet)
    {
        if (sheet == _selectedSheet || _workbook?.Sheets.All(item => item.Id != sheet) != false)
            return;
        CommitPendingInput();
        if (_grid is not null)
            _views[_selectedSheet] = _grid.Capture();
        CancelSearch();
        _tools.Protection.Close();
        _tools.Cleanup.Close();
        _tools.GoalSeek.Close();
        _selectedSheet = sheet;
        _tools.Charts.ResetSheet();
        _tools.Drawings.Reset();
        _tools.Notes.ResetSheet();
        _tools.SortOpen = false;
        _tools.FreezeOpen = false;
        BindGrid(resetView: true);
        _tools.RefreshSheets(_workbook.Sheets, _selectedSheet);
        _tools.Conditions.Refresh();
        _tools.Filters.Refresh();
        _tools.Print.Refresh();
        Activate();
    }

    private void AddSheet()
    {
        if (_workbook is null || !CanEdit)
            return;
        CommitPendingInput();
        int index = 1;
        while (_workbook.Sheets.Any(item => string.Equals(item.Name, $"Sheet{index}", StringComparison.OrdinalIgnoreCase)))
            index++;
        var sheet = Worksheet.Create($"Sheet{index}");
        if (Execute(new AddWorksheet(sheet)))
            SelectSheet(sheet.Id);
    }

    private void RenameSheet()
    {
        CommitPendingInput();
        if (CanEdit && ActiveSheet is { } sheet)
            Execute(new RenameWorksheet(sheet.Id, _tools.SheetName.Trim()));
    }

    private void RemoveSheet()
    {
        CommitPendingInput();
        if (CanEdit && ActiveSheet is { } sheet)
            Execute(new DeleteWorksheet(sheet.Id));
    }

    private void Fill(string mode)
    {
        CommitPendingInput();
        if (CanEdit && _grid is { } grid && ActiveSheet is { } sheet && Enum.TryParse<FillDirection>(mode, out var direction))
        {
            Execute(new FillRange(sheet.Id, grid.Selection, direction));
            Activate();
        }
    }

    private void SortSelection()
    {
        CommitPendingInput();
        if (!CanEdit || _grid is not { } grid || ActiveSheet is not { } sheet)
            return;
        var range = grid.Selection;
        int rows = range.Bottom - range.Top + 1 - (_tools.FirstRowIsHeader ? 1 : 0);
        if (rows < 2)
        {
            _tools.SortStatus = "请选择至少两行数据。标题行会留在原位。";
            return;
        }
        if (range.Count > 20_000)
        {
            _tools.SortStatus = "一次可排序的选区最多包含 20,000 个单元格。";
            return;
        }
        var columns = new HashSet<int>();
        var keys = ImmutableArray.CreateBuilder<SheetSortKey>();
        foreach (var key in _tools.SortKeys)
        {
            string label = key.Column.Trim();
            if (label.Length is < 1 or > 3 || !label.All(char.IsAsciiLetter) || !CellAddress.TryParse(label + "1", out var address) ||
                address.Column < range.Left || address.Column > range.Right || !columns.Add(address.Column))
            {
                _tools.SortStatus = "每个排序键都需要一个不同的选区内列字母。";
                return;
            }
            keys.Add(new(address.Column, key.Descending ? SortDirection.Descending : SortDirection.Ascending));
        }
        _tools.SortStatus = "";
        if (Execute(new SortRows(sheet.Id, range, keys.ToImmutable(), _tools.FirstRowIsHeader)))
            _tools.SortStatus = $"已重新排列 {rows:N0} 行。";
        else
            _tools.SortStatus = "选区顺序保持不变。";
    }

    private void FreezeSheet(string command)
    {
        CommitPendingInput();
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid) return;
        if (command == "Selection" && grid.Anchor == default)
        {
            Report?.Invoke("请选择冻结交界处右下方的单元格。");
            return;
        }
        var pane = command switch
        {
            "Row" => new FrozenWorksheetPane(1, sheet.FrozenPane.Columns),
            "Column" => new FrozenWorksheetPane(sheet.FrozenPane.Rows, 1),
            "Selection" => new FrozenWorksheetPane(grid.Anchor.Row, grid.Anchor.Column),
            _ => default
        };
        Execute(new SetFrozenPane(sheet.Id, pane));
    }

    private void EditStructure(string operation)
    {
        CommitPendingInput();
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid) return;
        var range = grid.Selection;
        int rows = range.Bottom - range.Top + 1, columns = range.Right - range.Left + 1;
        DocumentEdit? edit = operation switch
        {
            "InsertRows" => new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, range.Top, rows),
            "InsertColumns" => new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Column, range.Left, columns),
            "DeleteRows" => new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Row, range.Top, rows),
            "DeleteColumns" => new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Column, range.Left, columns),
            _ => null
        };
        if (edit is not null && Execute(edit)) Activate();
    }

    private void ApplyRowHeight()
    {
        CommitPendingInput();
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid) return;
        string text = _tools.RowHeightText.Trim();
        double? height = text.Length == 0 ? null :
            double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out double value) ? value : double.NaN;
        Execute(new SetWorksheetRowHeight(sheet.Id, grid.Anchor.Row, height));
    }

    private void EditMerges(string operation)
    {
        if (operation is "Across" or "ResetAcross")
        {
            Format(operation);
            return;
        }
        CommitPendingInput();
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid) return;
        var range = grid.Selection;
        var affected = sheet.Merges.Where(merge => merge.Range.Intersects(range)).ToArray();
        if (operation == "Unmerge")
        {
            if (affected.Length > 0 && Execute(new EditBatch([.. affected.Select(merge => new DeleteWorksheetMerge(sheet.Id, merge.Id))])))
                Activate();
            return;
        }
        if (range.Count < 2)
        {
            Report?.Invoke("请选择至少两个单元格。");
            return;
        }
        var matching = affected.FirstOrDefault(item => range.Top == item.Range.Top && range.Bottom == item.Range.Bottom &&
            range.Left == item.Range.Left && range.Right == item.Range.Right);
        var merged = matching ?? new WorksheetMerge(Guid.NewGuid(), range);
        if (Execute(new SetWorksheetMerge(sheet.Id, merged, Center: operation == "Center")))
            Activate();
    }

    private void UpdateSelection()
    {
        if (_grid is not { } grid || ActiveSheet is not { } sheet)
            return;
        _tools.Address = grid.Selection.ToString();
        var active = sheet.Cells.GetValueOrDefault(grid.Anchor);
        var spill = _calculation?.SpillAt(sheet.Id, grid.Anchor);
        var pivot = sheet.PivotAt(grid.Anchor);
        var fixedArray = sheet.ArrayFormulaAt(grid.Anchor);
        bool spillDestination = spill is not null && spill.Anchor != grid.Anchor;
        bool formulaHidden = (active?.IsFormula == true || fixedArray is not null) &&
            !WorksheetProtectionPolicy.CanShowFormula(sheet, fixedArray?.Anchor ?? grid.Anchor);
        bool cellUnlocked = WorksheetProtectionPolicy.CanWriteCell(sheet, grid.Anchor);
        if (_formulaBox is not null)
            _formulaBox.IsReadOnly = !CanEdit || !cellUnlocked || formulaHidden || spillDestination || pivot is not null || fixedArray is not null;
        _tools.Formula = spillDestination ? grid.Display(grid.Anchor) : formulaHidden ? "" :
            fixedArray is not null ? "{" + PresentFormula(sheet.Cells[fixedArray.Anchor].Input) + "}" :
            active is { IsFormula: true } ? PresentFormula(active.Input) :
            active is { IsFormula: false, Style.NumberFormat: CellNumberFormat.Date or CellNumberFormat.Time or CellNumberFormat.DateTime }
            && _calculation is { } calculation && calculation.Value(sheet.Id, grid.Anchor) is { Kind: FormulaValueKind.Number, Number: >= 0 } serial
            ? serial.Display(active.Style, culture: null, calculation.DateSystem) : active?.Input ?? "";
        _formulaDirty = false;
        var selected = grid.Selection;
        _tools.SelectionRange = selected.ToString();
        _tools.RefreshRowHeight(sheet, grid.Anchor.Row);
        var reading = active?.ImportedCache is not null || fixedArray is not null || _workbook?.ExternalLinks.IsEmpty == false
            ? _calculation?.Inspect(sheet.Id, grid.Anchor) : null;
        bool stale = reading?.ImportedStaleValue is not null;
        bool externalStale = reading is { ExternalSources.IsEmpty: false } observation &&
            observation.ExternalSources.Any(source => source.State != WorkbookExternalLinkState.Verified);
        _tools.Validation.Refresh(sheet, grid.Anchor, selected);
        _tools.Tables.Refresh(sheet, grid.Anchor, selected);
        _tools.Pivots.Sync(sheet, grid.Anchor, selected);
        _tools.ArrayFormulas.Sync(sheet, grid.Anchor, selected);
        _tools.Sparklines.Sync(sheet, grid.Anchor, selected);
        _tools.Protection.Refresh();
        _tools.Notes.Refresh(sheet, grid.Anchor);
        _tools.Audit.RefreshSelection();
        _tools.Outline.Refresh();
        SetStatus($"{sheet.Name}  ·  {selected}" + (selected.Count > 1 ? $"  ·  {selected.Count:N0} 个单元格" : "")
            + (formulaHidden ? "  ·  公式已隐藏" : !cellUnlocked ? "  ·  单元格已锁定" : "")
            + (stale ? "  ·  原工作簿缓存，需重算" : "")
            + (externalStale ? "  ·  外部链接缓存未验证" : "")
            + SpillStatus(spill, spillDestination)
            + (fixedArray is not null ? $"  ·  固定数组 {fixedArray.Range} · 整体编辑" : "")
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
            WorksheetSpillBlockage.OtherSpill => "该处已有溢出结果",
            _ => "超出工作表边界"
        };
        return spill.Obstruction is { } address ? $"  ·  溢出 {spill.Range} 受阻于 {address}（{cause}）"
            : $"  ·  {spill.Rows} 行 × {spill.Columns} 列 · {cause}";
    }

    private void SelectionChanged(object? sender, EventArgs e) => UpdateSelection();
    private void OpenGridFilter(CellAddress address) => _tools.Filters.OpenAt(address);
    private void FormulaChanged(object sender, TextChangedEventArgs e) => _formulaDirty = _formulaBox?.IsKeyboardFocused == true;
    private void InputCell(object? sender, GridCellEdit e) => SetInput(e.Address, e.Text);

    private void SetInput(CellAddress address, string content, CellValueKind kind = CellValueKind.Auto)
    {
        if (ActiveSheet is not { } sheet || !CanEdit)
            return;
        _formulaDirty = false;
        var previous = sheet.Cells.GetValueOrDefault(address);
        if (kind == CellValueKind.Auto && previous is { IsFormula: true } && content == PresentFormula(previous.Input))
            return;
        if (kind == CellValueKind.Auto && content.StartsWith('=') && !CanonicalFormula(content, out content))
        {
            Report?.Invoke("请输入符合所选语言语法的公式。");
            return;
        }
        if (previous is not null && previous.Input == content && (kind == CellValueKind.Auto || previous.ValueKind == kind))
            return;
        var cell = CellFromText(sheet, address, previous, content, kind);
        SubmitValidatedInput(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, cell)));
        UpdateSelection();
    }

    private void FormulaKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            const ModifierKeys arrayKeys = ModifierKeys.Control | ModifierKeys.Shift;
            if ((Keyboard.Modifiers & arrayKeys) == arrayKeys && _formulaBox is { IsReadOnly: false } field)
            {
                _formulaDirty = false;
                _tools.ArrayFormulas.ApplyFromFormulaBar(field.Text);
                UpdateSelection();
            }
            else CommitPendingInput();
            Activate();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            UpdateSelection();
            Activate();
            e.Handled = true;
        }
    }

    private void AddressKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        GoToAddress();
        e.Handled = true;
    }

    private void GoToAddress()
    {
        if (_addressBox is null || _grid is not { } grid) return;
        var terms = _addressBox.Text.Split(':', 2);
        if (!CellAddress.TryParse(terms[0], out var start)) { ReportInvalidAddress(); return; }
        var end = start;
        if (terms.Length == 2 && !CellAddress.TryParse(terms[1], out end)) { ReportInvalidAddress(); return; }
        CommitPendingInput();
        grid.Select(start, end, scroll: true);
        _tools.Address = grid.Selection.ToString();
        Activate();

        void ReportInvalidAddress() => Report?.Invoke("请输入 A1 或 A1:D4 形式的单元格地址。");
    }

    private void Format(string mode)
    {
        CommitPendingInput();
        if (!CanEdit || ActiveSheet is not { } sheet || _grid is not { } grid)
            return;
        var range = grid.Selection;
        if (range.Count > 20_000)
        {
            Report?.Invoke("一次最多可设置 20,000 个单元格的格式。");
            return;
        }
        if (mode == "Across" && sheet.Merges.Any(merge => merge.Range.Intersects(range)))
        {
            Report?.Invoke("取消合并后可为这些单元格设置跨列居中。");
            return;
        }
        var edits = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        var existing = sheet.Cells.GetValueOrDefault(grid.Anchor)?.Style ?? new CellStyle();
        for (int row = range.Top; row <= range.Bottom; row++)
        for (int column = range.Left; column <= range.Right; column++)
        {
            var address = new CellAddress(row, column);
            var cell = sheet.Cells.GetValueOrDefault(address) ?? new Cell("");
            var style = cell.Style ?? new CellStyle();
            if (mode == "ResetAcross" && style.HorizontalAlignment != CellHorizontalAlignment.CenterAcross) continue;
            var updated = mode switch
            {
                "Bold" => style with { Bold = !existing.Bold },
                "Fill" => style with { Fill = existing.Fill is null ? "#E1EFE3" : null },
                "Across" => style with { HorizontalAlignment = CellHorizontalAlignment.CenterAcross },
                "ResetAcross" => style with { HorizontalAlignment = CellHorizontalAlignment.General },
                _ => style with { NumberFormat = Enum.Parse<CellNumberFormat>(mode) }
            };
            edits[address] = cell with { Style = updated };
        }
        Execute(new SetCells(sheet.Id, edits.ToImmutable()));
        Activate();
    }

    private void Clear(object? sender, EventArgs e)
    {
        if (!CanEdit || _grid is not { } grid || ActiveSheet is not { } sheet)
            return;
        var visibility = _calculation?.GetRowVisibility(sheet.Id) ?? WorksheetRowVisibility.All;
        var columns = _calculation?.GetColumnVisibility(sheet.Id) ?? WorksheetColumnVisibility.All;
        var selection = grid.Selection;
        var edits = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        if (selection.Count < sheet.Cells.Count)
        {
            int last = visibility.CountBefore(selection.Bottom + 1);
            for (int rank = visibility.CountBefore(selection.Top); rank < last; rank++)
            {
                int row = visibility.RowAt(rank);
                int lastColumn = columns.CountBefore(selection.Right + 1);
                for (int columnRank = columns.CountBefore(selection.Left); columnRank < lastColumn; columnRank++)
                {
                    int column = columns.ColumnAt(columnRank);
                    var address = new CellAddress(row, column);
                    if (sheet.Cells.TryGetValue(address, out var cell)) ClearCell(address, cell);
                }
            }
        }
        else
        {
            foreach (var (address, cell) in sheet.Cells)
                if (selection.Contains(address) && visibility.IsVisible(address.Row) && columns.IsVisible(address.Column))
                    ClearCell(address, cell);
        }
        if (edits.Count != 0) Execute(new SetCells(sheet.Id, edits.ToImmutable()));

        void ClearCell(CellAddress address, Cell cell)
        {
            if (grid.MergeAnchor(address) == address)
                edits[address] = cell.Style is null ? null : new Cell("", Style: cell.Style);
        }
    }

    private void Copy(object? sender, EventArgs e)
        => CopySelection();

    private void Cut(object? sender, EventArgs e)
    {
        if (CanEdit && CopySelection())
            Clear(sender, e);
    }

    private bool CopySelection()
    {
        if (_grid is not { } grid || ActiveSheet is not { } sheet || _calculation is null)
            return false;
        var range = grid.Selection;
        var visibility = _calculation.GetRowVisibility(sheet.Id);
        var columns = _calculation.GetColumnVisibility(sheet.Id);
        int first = visibility.CountBefore(range.Top), end = visibility.CountBefore(range.Bottom + 1);
        int firstColumn = columns.CountBefore(range.Left), endColumn = columns.CountBefore(range.Right + 1);
        if (first == end || firstColumn == endColumn || !visibility.IsComplete) return false;
        if ((long)(end - first) * (endColumn - firstColumn) > 20_000)
        {
            Report?.Invoke("一次最多可复制 20,000 个单元格。");
            return false;
        }
        var text = new System.Text.StringBuilder();
        for (int rank = first; rank < end; rank++)
        {
            int row = visibility.RowAt(rank);
            if (rank > first) text.Append("\r\n");
            for (int columnRank = firstColumn; columnRank < endColumn; columnRank++)
            {
                int column = columns.ColumnAt(columnRank);
                if (columnRank > firstColumn) text.Append('\t');
                var address = new CellAddress(row, column);
                if (grid.MergeAnchor(address) == address)
                    text.Append(DelimitedText.Escape(_calculation.Value(sheet.Id, address).Display(culture: System.Globalization.CultureInfo.InvariantCulture), '\t'));
            }
        }
        try
        {
            Clipboard.SetText(text.ToString());
            return true;
        }
        catch (Exception error)
        {
            Report?.Invoke(error.Message);
            return false;
        }
    }

    private async void Paste(object? sender, EventArgs e) => await PasteAsync();

    private async Task PasteAsync()
    {
        if (_reviewingClipboard || _pastingImages || !CanEdit || _grid is not { } grid || Session is not { } session) return;
        try
        {
            CommitPendingInput();
            if (ActiveSheet is not { } sheet || Clipboard.GetDataObject() is not { } data) return;
            var destination = grid.Anchor;
            if (WorksClipboardHost.ReadTable(data) is { } table)
                await ReviewWorksheetPasteAsync(ExcelSdk.PreviewPasteTable(session.Snapshot, sheet.Id, destination, table), session, grid, "粘贴正文表格");
            else if (WorksClipboardHost.ReadRichHtml(data) is { } rich)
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
            var edits = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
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
                var previous = sheet.Cells.GetValueOrDefault(address);
                var kind = value.StartsWith('=') ? CellValueKind.Text : CellValueKind.Auto;
                edits[address] = CellFromText(sheet, address, previous, value, kind);
                bottom = Math.Max(bottom, address.Row);
                right = Math.Max(right, address.Column);
            }
            var anchor = grid.Anchor;
            SubmitValidatedInput(new SetCells(sheet.Id, edits.ToImmutable()),
                () => grid.Select(anchor, new CellAddress(bottom, right), scroll: false));
        }
        catch (InvalidDataException error) { Report?.Invoke(error.Message); }
    }

    private async Task SearchAsync()
    {
        if (_grid is not { } grid || ActiveSheet is not { } sheet || _tools.Query.Length == 0 || Session is not { } session)
            return;
        string query = _tools.Query;
        var after = grid.Anchor;
        var snapshot = session.Snapshot;
        CancelSearch();
        using var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        _tools.IsSearching = true;
        _tools.SearchStatus = "正在准备查找…";
        var progress = new Progress<WorksheetSearchProgress>(value =>
        {
            if (ReferenceEquals(_searchCancellation, cancellation) && value.ScannedCells is > 0 && value.ScannedCells < value.TotalCells)
                _tools.SearchStatus = $"已查找 {value.ScannedCells:N0} / {value.TotalCells:N0}";
        });
        try
        {
            var match = await Task.Run(() => WorksheetSearch.FindNext(snapshot, sheet.Id, query, after, progress, cancellation.Token), cancellation.Token);
            if (!ReferenceEquals(_searchCancellation, cancellation)) return;
            if (match.Address is { } found) _grid?.Select(found, found, scroll: true);
            _tools.SearchStatus = match.MatchCount == 0 ? "没有匹配项" : $"{match.MatchCount:N0} 个单元格";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!ReferenceEquals(_searchCancellation, cancellation)) return;
            _tools.SearchStatus = "工作表查找失败";
            Report?.Invoke(error.Message);
        }
        finally
        {
            if (ReferenceEquals(_searchCancellation, cancellation))
            {
                _searchCancellation = null;
                _tools.IsSearching = false;
            }
        }
    }

    private void CancelSearch(string status = "")
    {
        var previous = _searchCancellation;
        _searchCancellation = null;
        previous?.Cancel();
        _tools.IsSearching = false;
        _tools.SearchStatus = status;
    }

    public override void Dispose()
    {
        CancelSearch();
        _tools.Protection.Close();
        _tools.Audit.Dispose();
        _tools.ExternalLinks.Dispose();
        _tools.DataConnections.Dispose();
        _tools.GoalSeek.Dispose();
        _tools.Validation.Dispose();
        _tools.Filters.Dispose();
        if (_grid is not null)
        {
            _grid.DrawingPicker = null;
            _grid.ViewportChanged -= ChartViewportChanged;
            _grid.ViewportChanged -= RefreshNoteMarkers;
            _grid.FilterRequested -= OpenGridFilter;
        }
        if (_noteMarkers is not null) _noteMarkers.Grid = null;
        _chartOverlay?.Children.Clear();
        _chartViews.Clear();
        ClearDrawingViews();
        base.Dispose();
    }

    private sealed class SheetTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private string _address = "A1", _formula = "", _query = "", _status = "";
        private bool _visible, _searching;
        private string _sheetName = "";
        private bool _managerOpen;
        private bool _sortOpen, _firstRowIsHeader;
        private string _selectionRange = "A1", _sortStatus = "";
        private bool _freezeOpen, _structureOpen, _formatToolsOpen, _mergeToolsOpen;
        private string _freezeStatus = "未冻结";
        private string _rowHeightText = "";
        private (Guid Sheet, int Row, double? Height) _rowHeight;

        internal SheetTools(ExcelEditor owner)
        {
            _owner = owner;
            Validation = new ValidationTools(owner);
            Filters = new FilterTools(owner);
            Conditions = new ConditionalTools(owner);
            Tables = new TableTools(owner);
            Pivots = new PivotTools(owner);
            Print = new PrintTools(owner);
            Protection = new ProtectionTools(owner);
            Cleanup = new CleanupTools(owner);
            Charts = new ChartTools(owner);
            Notes = new NoteTools(owner);
            Audit = new FormulaAuditTools(owner);
            ExternalLinks = new ExternalLinkTools(owner);
            DataConnections = new DataConnectionTools(owner);
            Outline = new OutlineTools(owner);
            GoalSeek = new GoalSeekTools(owner);
            ArrayFormulas = new ArrayFormulaTools(owner);
            Sparklines = new SparklineTools(owner);
            Drawings = new DrawingTools(owner);
            Names = new DefinedNameTools(owner, () => { SortOpen = false; Validation.Close(); Conditions.Close(); Filters.Close(); Tables.Close(); Pivots.Close(); Print.Close(); Cleanup.Close(); Charts.Close(); Notes.Close(); Audit.Close(); Outline.Close(); GoalSeek.Close(); ArrayFormulas.Close(); Sparklines.Close(); });
            AddSheetCommand = new(owner.AddSheet, () => owner.CanEditStructure);
            RenameSheetCommand = new(owner.RenameSheet, () => owner.CanEditStructure);
            RemoveSheetCommand = new(owner.RemoveSheet, () => owner.CanEditStructure && owner._workbook?.Sheets.Length > 1);
            ManageSheetCommand = new(() => ManagerOpen = !ManagerOpen);
            FillCommand = new(value => { if (value is string direction) owner.Fill(direction); }, _ => owner.CanEdit);
            PasteCommand = new(() => _ = owner.PasteAsync(), () => owner.CanEdit && owner._grid is not null);
            EditCommand = new(owner.CommitPendingInput, () => owner.CanEdit);
            FormatCommand = new(value => { if (value is string mode) owner.Format(mode); }, _ => owner.CanEdit);
            ToggleFormatTools = new(() => FormatToolsOpen = !FormatToolsOpen);
            SetCalendar = new(value => { if (value is string mode) owner.ChangeDateSystem(mode); }, _ => owner.CanEdit);
            ToggleMergeTools = new(() => MergeToolsOpen = !MergeToolsOpen, () => owner.CanEdit);
            EditMergeCommand = new(value => { if (value is string mode) owner.EditMerges(mode); }, _ => owner.CanEdit);
            FindCommand = new(() => _ = owner.SearchAsync(), () => !_searching && _query.Length != 0);
            StopSearchCommand = new(() => owner.CancelSearch("已停止查找"), () => _searching);
            DismissCommand = new(() => { SearchVisible = false; owner.Activate(); });
            ToggleSortCommand = new(() => SortOpen = !SortOpen, () => owner.CanEdit);
            AddSortKeyCommand = new(AddSortKey, () => SortKeys.Count < 8);
            ApplySortCommand = new(owner.SortSelection, () => owner.CanEdit && SortKeys.Count > 0);
            ToggleFreezeCommand = new(() => FreezeOpen = !FreezeOpen, () => owner.CanEdit);
            GoToAddressCommand = new(owner.GoToAddress);
            FreezeCommand = new(value => { if (value is string command) owner.FreezeSheet(command); }, _ => owner.CanEdit);
            ToggleStructureCommand = new(() => StructureOpen = !StructureOpen, () => owner.CanEdit);
            StructureCommand = new(value => { if (value is string operation) owner.EditStructure(operation); }, _ => owner.CanEdit);
            ApplyRowHeightCommand = new(owner.ApplyRowHeight, () => owner.CanEdit &&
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
        public DefinedNameTools Names { get; }
        public ValidationTools Validation { get; }
        public FilterTools Filters { get; }
        public ConditionalTools Conditions { get; }
        public TableTools Tables { get; }
        public PivotTools Pivots { get; }
        public PrintTools Print { get; }
        public ProtectionTools Protection { get; }
        public CleanupTools Cleanup { get; }
        public ChartTools Charts { get; }
        public NoteTools Notes { get; }
        public FormulaAuditTools Audit { get; }
        public ExternalLinkTools ExternalLinks { get; }
        public DataConnectionTools DataConnections { get; }
        public OutlineTools Outline { get; }
        public GoalSeekTools GoalSeek { get; }
        public ArrayFormulaTools ArrayFormulas { get; }
        public SparklineTools Sparklines { get; }
        public DrawingTools Drawings { get; }
        public ObservableCollection<SortKeyRow> SortKeys { get; } = [];
        public WorksCommand AddSheetCommand { get; }
        public WorksCommand RenameSheetCommand { get; }
        public WorksCommand RemoveSheetCommand { get; }
        public WorksCommand PasteCommand { get; }
        public WorksCommand ManageSheetCommand { get; }
        public WorksCommand FillCommand { get; }
        public WorksCommand EditCommand { get; }
        public WorksCommand GoToAddressCommand { get; }
        public WorksCommand FormatCommand { get; }
        public WorksCommand ToggleFormatTools { get; }
        public WorksCommand SetCalendar { get; }
        public WorksCommand ToggleMergeTools { get; }
        public WorksCommand EditMergeCommand { get; }
        public WorksCommand FindCommand { get; }
        public WorksCommand StopSearchCommand { get; }
        public WorksCommand DismissCommand { get; }
        public WorksCommand ToggleSortCommand { get; }
        public WorksCommand AddSortKeyCommand { get; }
        public WorksCommand ApplySortCommand { get; }
        public WorksCommand ToggleFreezeCommand { get; }
        public WorksCommand FreezeCommand { get; }
        public WorksCommand ToggleStructureCommand { get; }
        public WorksCommand StructureCommand { get; }
        public WorksCommand ApplyRowHeightCommand { get; }
        public string RowHeightText { get => _rowHeightText; set => Set(ref _rowHeightText, value); }
        public string Address { get => _address; set => Set(ref _address, value); }
        public string Formula { get => _formula; set => Set(ref _formula, value); }
        public string Query
        {
            get => _query;
            set { if (Set(ref _query, value)) { _owner.CancelSearch(); FindCommand.Requery(); } }
        }
        public string SearchStatus { get => _status; set => Set(ref _status, value); }
        public bool SearchVisible
        {
            set
            {
                if (!Set(ref _visible, value)) return;
                Notify(nameof(SearchVisibility));
                if (!value) _owner.CancelSearch();
            }
        }
        public bool IsSearching
        {
            get => _searching;
            set
            {
                if (!Set(ref _searching, value)) return;
                Notify(nameof(StopSearchVisibility));
                FindCommand.Requery();
                StopSearchCommand.Requery();
            }
        }
        public Visibility StopSearchVisibility => UiState.Visible(_searching);
        public Visibility SearchVisibility => UiState.Visible(_visible);
        public string SheetName { get => _sheetName; set => Set(ref _sheetName, value); }
        public bool ManagerOpen
        {
            get => _managerOpen;
            set
            {
                if (Set(ref _managerOpen, value))
                {
                    Notify(nameof(ManagerVisibility));
                    if (value) SheetName = _owner.ActiveSheet?.Name ?? "";
                }
            }
        }
        public Visibility ManagerVisibility => UiState.Visible(_managerOpen);
        public bool SortOpen
        {
            get => _sortOpen;
            set
            {
                if (!Set(ref _sortOpen, value)) return;
                Notify(nameof(SortVisibility));
                if (!value) return;
                Names.Close();
                Validation.Close();
                Conditions.Close();
                Filters.Close();
                Tables.Close();
                Print.Close();
                Cleanup.Close();
                Charts.Close();
                Sparklines.Close();
                Notes.Close();
                Audit.Close();
                Outline.Close();
                SortKeys.Clear();
                FirstRowIsHeader = false;
                SortStatus = "";
                AddSortKey();
            }
        }
        public Visibility SortVisibility => UiState.Visible(SortOpen);
        public string SelectionRange
        {
            get => _selectionRange;
            set { if (Set(ref _selectionRange, value)) SortStatus = ""; }
        }
        public bool FirstRowIsHeader { get => _firstRowIsHeader; set => Set(ref _firstRowIsHeader, value); }
        public string SortStatus { get => _sortStatus; set => Set(ref _sortStatus, value); }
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
            set { if (Set(ref _formatToolsOpen, value)) Notify(nameof(FormatToolsVisibility)); }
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

        private void AddSortKey()
        {
            var row = new SortKeyRow(this);
            if (_owner._grid is { } grid)
            {
                var selected = grid.Selection;
                row.Column = Enumerable.Range(selected.Left, selected.Right - selected.Left + 1)
                    .Select(CellAddress.ColumnLabel)
                    .FirstOrDefault(label => SortKeys.All(key => !key.Column.Equals(label, StringComparison.OrdinalIgnoreCase))) ?? "";
            }
            SortKeys.Add(row);
            RefreshSortKeys();
        }

        internal void RemoveSortKey(SortKeyRow row)
        {
            if (SortKeys.Count <= 1) return;
            SortKeys.Remove(row);
            RefreshSortKeys();
        }

        private void RefreshSortKeys()
        {
            for (int index = 0; index < SortKeys.Count; index++)
            {
                SortKeys[index].Label = index == 0 ? "首要列" : $"第 {index + 1} 键";
                SortKeys[index].RemoveCommand.Requery();
            }
            AddSortKeyCommand.Requery();
            ApplySortCommand.Requery();
        }

        internal void RefreshCommands()
        {
            AddSheetCommand.Requery(); EditCommand.Requery(); PasteCommand.Requery(); FormatCommand.Requery(); SetCalendar.Requery();
            ToggleMergeTools.Requery(); EditMergeCommand.Requery();
            RenameSheetCommand.Requery(); RemoveSheetCommand.Requery(); FillCommand.Requery();
            ToggleSortCommand.Requery(); ApplySortCommand.Requery();
            ToggleFreezeCommand.Requery(); FreezeCommand.Requery();
            ToggleStructureCommand.Requery(); StructureCommand.Requery();
            ApplyRowHeightCommand.Requery();
            Names.UpdateCommands();
            Validation.UpdateCommands();
            Conditions.UpdateCommands();
            Tables.RefreshCommands();
            Pivots.Requery();
            GoalSeek.Requery();
            ArrayFormulas.Refresh();
            Sparklines.Refresh();
            Filters.UpdateCommands();
            Print.UpdateCommands();
            Protection.Refresh();
            Cleanup.UpdateCommands();
            Charts.UpdateCommands();
            Notes.RefreshCommands();
            Outline.Refresh();
        }

        internal void RefreshRowHeight(Worksheet sheet, int row)
        {
            double? height = sheet.RowHeights.TryGetValue(row, out double current) ? current : null;
            var state = (sheet.Id, row, height);
            if (state == _rowHeight) return;
            _rowHeight = state;
            RowHeightText = height?.ToString("G", CultureInfo.CurrentCulture) ?? "";
        }

        internal void RefreshSheets(ImmutableArray<Worksheet> sheets, Guid selected)
        {
            if (!Sheets.Select(tab => tab.Id).SequenceEqual(sheets.Select(sheet => sheet.Id)))
            {
                Sheets.Clear();
                foreach (var sheet in sheets)
                    Sheets.Add(new SheetTab(sheet.Id, sheet.Name, () => _owner.SelectSheet(sheet.Id)));
            }
            for (int i = 0; i < Sheets.Count; i++)
            {
                var tab = Sheets[i];
                tab.Name = sheets[i].Name;
                tab.IsCurrent = tab.Id == selected;
            }
            var sheetModel = sheets.FirstOrDefault(sheet => sheet.Id == selected);
            SheetName = sheetModel?.Name ?? "";
            FreezeStatus = sheetModel?.FrozenPane is { IsActive: true } pane ? $"已冻结 {pane.Rows} 行 · {pane.Columns} 列" : "未冻结";
            Notify(nameof(Calendar1900));
            Notify(nameof(Calendar1904));
            RefreshCommands();
        }
    }

    private sealed class SortKeyRow : Bindable
    {
        private string _label = "", _column = "";
        private bool _descending;

        internal SortKeyRow(SheetTools tools)
        {
            DirectionCommand = new(() => Descending = !Descending);
            RemoveCommand = new(() => tools.RemoveSortKey(this), () => tools.SortKeys.Count > 1);
        }

        public string Label { get => _label; set => Set(ref _label, value); }
        public string Column { get => _column; set => Set(ref _column, value); }
        public bool Descending
        {
            get => _descending;
            private set { if (Set(ref _descending, value)) Notify(nameof(Direction)); }
        }
        public string Direction => Descending ? "降序" : "升序";
        public WorksCommand DirectionCommand { get; }
        public WorksCommand RemoveCommand { get; }
    }

    private sealed class SheetTab(Guid id, string name, Action select) : Bindable
    {
        private bool _current;
        private string _name = name;
        public Guid Id { get; } = id;
        public string Name { get => _name; set => Set(ref _name, value); }
        public WorksCommand SelectCommand { get; } = new(select);
        public bool IsCurrent { get => _current; set => Set(ref _current, value); }
    }
}
