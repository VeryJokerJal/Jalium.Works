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
        private bool _open, _draft, _local, _refreshing;
        private string _name = "", _formula = "", _status = "";
        private DefinedNameRow? _selected;

        internal DefinedNameTools(ExcelEditor owner, Action closeSort)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (IsOpen) { Close(); _owner.Activate(); return; }
                closeSort();
                SetOpen(true);
                Refresh();
            });
            New = new(() => Start(function: false), () => _owner.CanEdit && _owner.ActiveSheet is not null);
            NewFunction = new(() => Start(function: true), () => _owner.CanEdit && _owner.ActiveSheet is not null);
            Save = new(Commit, () => CanWrite);
            Delete = new(Remove, () => _owner.CanEdit && Selected is not null);
        }

        public ObservableCollection<DefinedNameRow> Rows { get; } = [];
        public WorksCommand Toggle { get; }
        public WorksCommand New { get; }
        public WorksCommand NewFunction { get; }
        public WorksCommand Save { get; }
        public WorksCommand Delete { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility EmptyVisibility => UiState.Visible(Rows.Count == 0);
        public Visibility FormVisibility => UiState.Visible(_draft || Selected is not null);
        public Visibility ScopeVisibility => UiState.Visible(_draft);
        public bool CanWrite => _owner.CanEdit && (_draft || Selected is not null);
        public bool NameReadOnly => !_draft || !CanWrite;
        public bool FormulaReadOnly => !CanWrite;
        public bool CanChooseScope => _draft && CanWrite;
        public string Name { get => _name; set => Set(ref _name, value); }
        public string Formula { get => _formula; set => Set(ref _formula, value); }
        public bool Local { get => _local; set => Set(ref _local, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }

        public DefinedNameRow? Selected
        {
            get => _selected;
            set
            {
                if (_refreshing || !Set(ref _selected, value)) return;
                _draft = false;
                Name = value?.Definition.Name ?? "";
                Formula = value?.Formula ?? "";
                Local = value?.Definition.WorksheetId is not null;
                Status = "";
                UpdateCommands();
            }
        }

        internal void Close() => SetOpen(false);

        internal void RefreshFormulaLocale(WorksheetFormulaLocale previous)
        {
            if (!IsOpen) return;
            var scope = CurrentScope();
            string draft = _owner.ChangeFormulaLocale(Formula, previous, scope);
            Refresh();
            Formula = draft;
        }

        private Guid? CurrentScope() =>
            Selected?.Definition.WorksheetId ?? (_draft && Local ? _owner.ActiveSheet?.Id : null);

        private void SetOpen(bool open)
        {
            if (!Set(ref _open, open, nameof(IsOpen))) return;
            Notify(nameof(Visibility));
        }

        internal void Refresh()
        {
            if (!_open || _owner._workbook is not { } book) return;
            var scopes = book.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
            var rows = book.DefinedNames.Where(definition => !definition.Hidden &&
                    !definition.Name.StartsWith("_xlnm.", StringComparison.OrdinalIgnoreCase))
                .OrderBy(definition => definition.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(definition => definition.WorksheetId)
                .Select(definition => new DefinedNameRow(definition,
                    definition.WorksheetId is { } id ? scopes[id] : "整个工作簿",
                    ExcelSdk.LocalizeFormula(definition.Formula, _owner.FormulaLocale, book, definition.WorksheetId))).ToArray();
            if (Rows.SequenceEqual(rows)) return;
            var selectedId = Selected?.Definition.Id;
            _refreshing = true;
            try
            {
                Rows.Clear();
                foreach (var row in rows) Rows.Add(row);
            }
            finally { _refreshing = false; }
            if (selectedId is { } target) Selected = rows.FirstOrDefault(row => row.Definition.Id == target);
            Notify(nameof(EmptyVisibility));
        }

        private void Start(bool function)
        {
            if (!_owner.CanEdit || _owner.ActiveSheet is not { } sheet) return;
            _owner.CommitPendingInput();
            Selected = null;
            _draft = true;
            Name = "";
            Local = false;
            Status = function ? "保存后可在单元格中用 =名称(参数) 调用。" : "";
            var range = _owner._grid?.Selection ?? new CellRange(default, default);
            string first = Absolute(range.Top, range.Left), last = Absolute(range.Bottom, range.Right);
            string scope = sheet.Name.Replace("'", "''", StringComparison.Ordinal);
            Formula = function ? ExcelSdk.LocalizeFormula("=LAMBDA(value,value)", _owner.FormulaLocale)
                : first == last ? $"='{scope}'!{first}" : $"='{scope}'!{first}:{last}";
            UpdateCommands();
        }

        private static string Absolute(int row, int column)
            => $"${CellAddress.ColumnLabel(column)}${(row + 1).ToString(CultureInfo.InvariantCulture)}";

        private void Commit()
        {
            if (!CanWrite) return;
            string expression = Formula.Trim();
            if (Name.Trim().Length == 0 || expression.Length == 0)
            {
                Status = "请输入名称和引用。";
                return;
            }
            _owner.CommitPendingInput();
            if (!expression.StartsWith('=')) expression = "=" + expression;
            if (!ExcelSdk.TryCanonicalFormula(expression, _owner.FormulaLocale, out expression, _owner._workbook, CurrentScope()))
            {
                Status = "请输入符合所选语言语法的公式。";
                return;
            }
            var definition = Selected?.Definition;
            var next = definition is not null ? definition with { Formula = expression }
                : new WorkbookDefinedName(Guid.NewGuid(), Name.Trim(), Local ? _owner.ActiveSheet?.Id : null, expression);
            if (_owner.Execute(new SetWorkbookName(next)) || next == definition)
            {
                Selected = Rows.FirstOrDefault(row => row.Definition.Id == next.Id);
                Status = "已保存名称。";
            }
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
            New.Requery();
            NewFunction.Requery();
            Save.Requery();
            Delete.Requery();
        }
    }
}
