using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Excel;

/// <summary>A replaceable template for selecting the workbook content used by a print preview.</summary>
[TemplatePart(Name = "PART_PrintFields", Type = typeof(FrameworkElement))]
public sealed class WorksheetPrintSetup : Control
{
    private Form? _form;
    private FrameworkElement? _fields;

    static WorksheetPrintSetup() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksheetPrintSetup),
        new FrameworkPropertyMetadata(typeof(WorksheetPrintSetup)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Form))]
    internal void Configure(WorkbookDocument workbook, Guid activeSheetId, ImmutableArray<Guid> sheetIds,
        ImmutableArray<CellRange> areas, Action<WorksheetPrintOptions> changeScope, Action changeDpi)
    {
        _form = new Form(workbook, activeSheetId, sheetIds, areas, changeScope, changeDpi);
        if (_fields is not null) _fields.DataContext = _form;
    }

    public override void OnApplyTemplate()
    {
        _fields?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _fields = GetTemplateChild("PART_PrintFields") as FrameworkElement;
        if (_fields is not null) _fields.DataContext = _form;
    }

    internal WorksheetPrintOptions Options => _form?.Options ?? new();
    internal double Dpi => _form?.Dpi ?? 144;

    internal void ShowStatus(string text, bool isError = false) => _form?.ShowStatus(text, isError);

    private sealed class Form : Bindable
    {
        private static readonly double[] DpiChoices = [96, 144, 300, 600];
        private readonly Guid _activeSheetId;
        private readonly ImmutableArray<Guid> _sheets;
        private readonly ImmutableArray<CellRange> _areas;
        private readonly Action<WorksheetPrintOptions> _changeScope;
        private readonly Action _changeDpi;
        private readonly string _workbookSummary;
        private readonly string _worksheetsSummary;
        private readonly string _selectionSummary;
        private WorksheetPrintScope _scope = WorksheetPrintScope.Workbook;
        private int _dpiIndex = 1;
        private string _message = "";
        private bool _hasError;

        internal Form(WorkbookDocument workbook, Guid activeSheetId, ImmutableArray<Guid> sheetIds,
            ImmutableArray<CellRange> areas, Action<WorksheetPrintOptions> changeScope, Action changeDpi)
        {
            _activeSheetId = activeSheetId;
            _areas = areas;
            _changeScope = changeScope;
            _changeDpi = changeDpi;
            var visible = workbook.Sheets.Where(sheet => sheet.IsVisible).ToArray();
            var selected = visible.Where(sheet => sheetIds.Contains(sheet.Id)).ToArray();
            _sheets = [.. selected.Select(sheet => sheet.Id)];
            var active = selected.FirstOrDefault(sheet => sheet.Id == activeSheetId);
            _workbookSummary = $"{visible.Length:N0} 个可见工作表";
            if (visible.Any(sheet => sheet.IsChartSheet)) _workbookSummary += " · 含图表工作表";
            _worksheetsSummary = Describe(selected.Select(sheet => sheet.Name), selected.Length);
            if (selected.Any(sheet => sheet.IsChartSheet)) _worksheetsSummary += " · 含图表工作表";
            _selectionSummary = active is { IsChartSheet: false } && !areas.IsDefaultOrEmpty
                ? $"{active.Name} · {Describe(areas.Select(range => range.ToString()), areas.Length)}"
                : "";

            ChooseWorkbook = new(() => SetScope(WorksheetPrintScope.Workbook));
            ChooseWorksheets = new(() => SetScope(WorksheetPrintScope.Worksheets), () => !_sheets.IsEmpty);
            ChooseSelection = new(() => SetScope(WorksheetPrintScope.Selection), () => _selectionSummary.Length != 0);
        }

        public WorksCommand ChooseWorkbook { get; }
        public WorksCommand ChooseWorksheets { get; }
        public WorksCommand ChooseSelection { get; }
        public bool WorkbookSelected => _scope == WorksheetPrintScope.Workbook;
        public bool WorksheetsSelected => _scope == WorksheetPrintScope.Worksheets;
        public bool SelectionSelected => _scope == WorksheetPrintScope.Selection;
        public string WorksheetChoice => _sheets.Length > 1 ? "选定工作表" : "当前工作表";
        public string ScopeSummary => _scope switch
        {
            WorksheetPrintScope.Worksheets => _worksheetsSummary,
            WorksheetPrintScope.Selection => _selectionSummary,
            _ => _workbookSummary
        };
        public string Message { get => _message; private set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); } }
        public bool HasError { get => _hasError; private set => Set(ref _hasError, value); }
        public Visibility MessageVisibility => UiState.Visible(Message.Length != 0);

        public int DpiIndex
        {
            get => _dpiIndex;
            set
            {
                if ((uint)value < DpiChoices.Length && Set(ref _dpiIndex, value)) _changeDpi();
            }
        }
        internal double Dpi => DpiChoices[DpiIndex];
        internal WorksheetPrintOptions Options => _scope switch
        {
            WorksheetPrintScope.Worksheets => new() { Scope = _scope, SheetIds = _sheets },
            WorksheetPrintScope.Selection => new() { Scope = _scope, SheetIds = [_activeSheetId], Selection = _areas },
            _ => new()
        };

        internal void ShowStatus(string text, bool isError)
        {
            HasError = isError;
            Message = text;
        }

        private void SetScope(WorksheetPrintScope scope)
        {
            if (_scope == scope) return;
            _scope = scope;
            Notify(nameof(WorkbookSelected));
            Notify(nameof(WorksheetsSelected));
            Notify(nameof(SelectionSelected));
            Notify(nameof(ScopeSummary));
            _changeScope(Options);
        }

        private static string Describe(IEnumerable<string> items, int count)
        {
            string label = string.Join("、", items.Take(3));
            return count > 3 ? $"{label} 等 {count:N0} 项" : label;
        }
    }
}
