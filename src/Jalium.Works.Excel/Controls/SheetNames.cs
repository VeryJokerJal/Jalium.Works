using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed record DefinedNameRow(WorkbookDefinedName Definition, string Scope, string Formula)
    {
        public string Name => Definition.Name;
    }

    private sealed class DefinedNameTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private bool _open, _draft, _local, _refreshing, _hidden, _showHidden;
        private string _name = "", _formula = "", _comment = "", _search = "", _preview = "", _status = "";
        private DefinedNameRow? _selected;
        private WorksheetLocation? _location;
        private CellAddress _anchor;

        internal DefinedNameTools(ExcelEditor owner, Action closeSort)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (IsOpen) { Close(); _owner.Activate(); return; }
                if (!_owner.TryCommitPendingInput()) return;
                closeSort();
                _owner._tools.FontStyles.Close();
                _owner._tools.Alignment.Close();
                _owner._tools.Decoration.Close();
                SetOpen(true);
                Refresh();
            }, () => _owner.ActiveSheet is { IsChartSheet: false });
            New = new(() => Start(function: false), () => _owner.CanEdit && _owner.ActiveSheet is { IsChartSheet: false });
            NewFunction = new(() => Start(function: true), () => _owner.CanEdit && _owner.ActiveSheet is { IsChartSheet: false });
            Save = new(Commit, () => CanWrite);
            Delete = new(Remove, () => _owner.CanEdit && Selected is not null);
            GoTo = new(() =>
            {
                if (_location is { } location && _owner.TryCommitPendingInput()) _owner.GoToLocation(location);
            }, () => _location is not null);
            ShowHiddenCommand = new(() =>
            {
                _showHidden = !_showHidden;
                Notify(nameof(ShowHidden));
                Refresh();
            });
        }

        public ObservableCollection<DefinedNameRow> Rows { get; } = [];
        public WorksCommand Toggle { get; }
        public WorksCommand New { get; }
        public WorksCommand NewFunction { get; }
        public WorksCommand Save { get; }
        public WorksCommand Delete { get; }
        public WorksCommand GoTo { get; }
        public WorksCommand ShowHiddenCommand { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility EmptyVisibility => UiState.Visible(Rows.Count == 0);
        public Visibility FormVisibility => UiState.Visible(_draft || Selected is not null);
        public Visibility ScopeVisibility => UiState.Visible(_draft);
        public bool CanWrite => _owner.CanEdit && (_draft || Selected is not null);
        public bool NameReadOnly => !CanWrite;
        public bool FormulaReadOnly => !CanWrite;
        public bool CanChooseScope => _draft && CanWrite;
        public bool ShowHidden => _showHidden;
        public string Search
        {
            get => _search;
            set { if (Set(ref _search, value)) Refresh(); }
        }
        public string Name { get => _name; set => Set(ref _name, value); }
        public string Formula { get => _formula; set => Set(ref _formula, value); }
        public string Comment { get => _comment; set => Set(ref _comment, value); }
        public bool Hidden { get => _hidden; set => Set(ref _hidden, value); }
        public bool Local { get => _local; set => Set(ref _local, value); }
        public string AnchorLabel => $"相对引用基准 · {_owner.DisplayAddress(_anchor)}";
        public string Preview
        {
            get => _preview;
            private set { if (Set(ref _preview, value)) Notify(nameof(PreviewVisibility)); }
        }
        public Visibility PreviewVisibility => UiState.Visible(Preview.Length != 0);
        public string Status { get => _status; private set => Set(ref _status, value); }

        public DefinedNameRow? Selected
        {
            get => _selected;
            set
            {
                if (_refreshing || !Set(ref _selected, value)) return;
                _draft = false;
                _anchor = _owner._grid?.Anchor ?? default;
                Name = value?.Definition.Name ?? "";
                Formula = value is not null && _owner._workbook is { } book
                    ? DisplayFormula(book, value.Definition.Formula, value.Definition.WorksheetId) : "";
                Comment = value?.Definition.Comment ?? "";
                Hidden = value?.Definition.Hidden ?? false;
                Local = value?.Definition.WorksheetId is not null;
                Status = "";
                RefreshPreview();
                UpdateCommands();
            }
        }

        internal void Close() => SetOpen(false);

        internal void RefreshFormulaPresentation(WorksheetFormulaLocale previousLocale, WorkbookReferenceStyle previousStyle)
        {
            if (!IsOpen) return;
            var scope = CurrentScope();
            string draft = Formula;
            if (_owner._workbook is { } book && TryCanonicalFormula(draft, previousLocale, previousStyle, book, scope, out string canonical))
                draft = LocalizeFormula(canonical, book, scope, _anchor);
            Refresh(preserveEditor: true);
            Formula = draft;
            Notify(nameof(AnchorLabel));
        }

        private Guid? CurrentScope() =>
            Selected?.Definition.WorksheetId ?? (_draft && Local ? _owner.ActiveSheet?.Id : null);

        private void SetOpen(bool open)
        {
            if (!Set(ref _open, open, nameof(IsOpen))) return;
            Notify(nameof(Visibility));
        }

        internal void Refresh(bool preserveEditor = false)
        {
            if (!_open || _owner._workbook is not { } book) return;
            var scopes = book.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
            string query = _search.Trim();
            var rows = book.DefinedNames.Where(definition => (_showHidden || !definition.Hidden) &&
                    !definition.Name.StartsWith("_xlnm.", StringComparison.OrdinalIgnoreCase) &&
                    (query.Length == 0 || definition.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                        definition.Comment?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true))
                .OrderBy(definition => definition.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(definition => definition.WorksheetId)
                .Select(definition => new DefinedNameRow(definition,
                    (definition.WorksheetId is { } id ? scopes[id] : "工作簿") + (definition.Hidden ? " · 隐藏" : ""),
                    LocalizeFormula(definition.Formula, book, definition.WorksheetId, default))).ToArray();
            if (Rows.SequenceEqual(rows)) { RefreshPreview(); return; }
            var selectedId = Selected?.Definition.Id;
            _refreshing = true;
            try
            {
                Rows.Clear();
                foreach (var row in rows) Rows.Add(row);
            }
            finally { _refreshing = false; }
            if (selectedId is { } target)
            {
                var selected = rows.FirstOrDefault(row => row.Definition.Id == target);
                if (preserveEditor && selected is not null) Set(ref _selected, selected, nameof(Selected));
                else Selected = selected;
            }
            Notify(nameof(EmptyVisibility));
        }

        private void Start(bool function)
        {
            if (!_owner.CanEdit || _owner.ActiveSheet is not { IsChartSheet: false } sheet ||
                _owner._workbook is not { } book || !_owner.TryCommitPendingInput()) return;
            Selected = null;
            _draft = true;
            _anchor = _owner._grid?.Anchor ?? default;
            Name = "";
            Comment = "";
            Hidden = false;
            Local = false;
            Preview = "";
            Status = function ? "保存后可在单元格中用 =名称(参数) 调用。" : "";
            var selection = _owner._grid?.SelectionSet ?? WorksheetSelection.Single(new(_anchor, _anchor));
            string formula = function ? "=LAMBDA(value,value)" : "=" + string.Join(',', selection.Areas.Select(RangeFormula));
            Formula = DisplayFormula(book, formula, null);
            UpdateCommands();

            string RangeFormula(CellRange range)
            {
                string first = Absolute(range.Top, range.Left), last = Absolute(range.Bottom, range.Right);
                string scope = sheet.Name.Replace("'", "''", StringComparison.Ordinal);
                return first == last ? $"'{scope}'!{first}" : $"'{scope}'!{first}:{last}";
            }
        }

        private string DisplayFormula(WorkbookDocument book, string formula, Guid? scope) =>
            LocalizeFormula(WorkbookReferences.RebaseDefinedNameFormula(formula, default, _anchor), book, scope, _anchor);

        private string LocalizeFormula(string formula, WorkbookDocument book, Guid? scope, CellAddress origin)
        {
            var locale = _owner.FormulaLocale;
            string localized = WorkbookCalculation.LocalizeDefinedNameFormula(formula, locale, book, scope);
            return _owner.ReferenceStyle == WorkbookReferenceStyle.R1C1
                ? WorkbookReferences.ToR1C1(localized, origin, locale == WorksheetFormulaLocale.DeDe) : localized;
        }

        private bool TryCanonicalFormula(string formula, WorksheetFormulaLocale locale, WorkbookReferenceStyle style,
            WorkbookDocument book, Guid? scope, out string canonical)
        {
            canonical = formula;
            if (style == WorkbookReferenceStyle.R1C1 &&
                !WorkbookReferences.TryFromR1C1(formula, _anchor, locale == WorksheetFormulaLocale.DeDe, out formula))
                return false;
            return WorkbookCalculation.TryCanonicalDefinedNameFormula(formula, locale, book, scope, out canonical);
        }

        private static string Absolute(int row, int column)
            => $"${CellAddress.ColumnLabel(column)}${(row + 1).ToString(CultureInfo.InvariantCulture)}";

        private void Commit()
        {
            if (!CanWrite || !_owner.TryCommitPendingInput() || _owner._workbook is not { } book) return;
            string name = Name.Trim();
            string expression = Formula.Trim();
            if (name.Length == 0 || expression.Length == 0)
            {
                Status = "请输入名称和引用。";
                return;
            }
            if (!expression.StartsWith('=')) expression = "=" + expression;
            if (!TryCanonicalFormula(expression, _owner.FormulaLocale, _owner.ReferenceStyle, book, CurrentScope(), out expression))
            {
                Status = "请输入符合当前语言和引用样式的公式。";
                return;
            }
            expression = WorkbookReferences.RebaseDefinedNameFormula(expression, _anchor, default);
            var definition = Selected?.Definition;
            if (definition is null && !Local && _owner.ActiveSheet is { } sheet)
            {
                var localNames = book.DefinedNames.Where(item => item.WorksheetId == sheet.Id)
                    .Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                expression = WorkbookReferences.QualifyCopiedNames(expression, localNames, sheet.Name);
            }
            string? comment = string.IsNullOrWhiteSpace(Comment) ? null : Comment;
            var next = definition is not null ? definition with { Formula = expression, Comment = comment, Hidden = Hidden }
                : new WorkbookDefinedName(Guid.NewGuid(), name, CurrentScope(), expression, Hidden, comment);
            if (!WorkbookNames.Valid(next with { Name = name }))
            {
                Status = "请输入有效的名称、公式和备注。";
                return;
            }

            bool renamed = definition is not null && !string.Equals(definition.Name, name, StringComparison.Ordinal);
            var set = new SetWorkbookName(next);
            DocumentEdit edit = set;
            if (renamed)
            {
                var rename = new RenameWorkbookName(next.Id, name);
                edit = next == definition ? rename : new EditBatch([set, rename]);
            }
            if (_owner.Execute(edit) || !renamed && next == definition)
            {
                if (next.Hidden && !_showHidden)
                {
                    _showHidden = true;
                    Notify(nameof(ShowHidden));
                    Refresh();
                }
                Selected = Rows.FirstOrDefault(row => row.Definition.Id == next.Id);
                Status = renamed ? "已重命名并更新相关引用。" : "已保存名称。";
            }
        }

        private void RefreshPreview()
        {
            _location = null;
            Preview = "";
            if (Selected is { } selected && _owner._calculation is { } calculation &&
                _owner._workbook is { } book && _owner.ActiveSheet is { IsChartSheet: false } sheet)
            {
                var inspected = calculation.InspectDefinedName(selected.Definition.Id, sheet.Id, _anchor);
                if (!inspected.Areas.IsEmpty)
                {
                    var target = book.Sheets.First(item => item.Id == inspected.Areas[0].SheetId);
                    if (target.IsVisible)
                        _location = new(target.Id, WorksheetSelection.Create(inspected.Areas.Select(area => area.Range)));
                    Preview = inspected.Areas.Length == 1 ? $"{target.Name} · {inspected.Areas[0].Range}" :
                        $"{target.Name} · {inspected.Areas.Length} 个区域";
                }
                else Preview = inspected.IsCallable ? "LAMBDA 函数" : inspected.Value.Display(culture: CultureInfo.CurrentCulture);
            }
            GoTo.Requery();
        }

        private void Remove()
        {
            if (_owner.CanEdit && Selected is { } row && _owner.Execute(new DeleteWorkbookName(row.Definition.Id)))
                Status = "已删除名称。";
        }

        internal void UpdateCommands()
        {
            Notify(nameof(FormVisibility));
            Notify(nameof(ScopeVisibility));
            Notify(nameof(NameReadOnly));
            Notify(nameof(FormulaReadOnly));
            Notify(nameof(CanChooseScope));
            Notify(nameof(AnchorLabel));
            Toggle.Requery();
            New.Requery();
            NewFunction.Requery();
            Save.Requery();
            Delete.Requery();
        }
    }
}
