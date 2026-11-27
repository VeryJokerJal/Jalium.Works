using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class ValidationTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Guid _sheet;
        private CellAddress _anchor;
        private CellRange _range;
        private WorksheetValidation? _rule;
        private WorkbookDateSystem _dateSystem;
        private bool _open, _choosing, _allowBlank = true, _showDropDown = true;
        private WorksheetValidationKind _kind;
        private WorksheetValidationOperator _comparison;
        private string _first = "", _second = "", _choices = "", _prompt = "", _error = "", _status = "";
        private string? _selectedChoice;

        internal ValidationTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (IsOpen) { Close(); owner.Activate(); return; }
                DismissOtherPanels();
                CloseChooser();
                SetOpen(true);
            }, () => owner.ActiveSheet is not null);
            ToggleChooser = new(() =>
            {
                if (_choosing) { CloseChooser(); owner.Activate(); return; }
                if (_rule is not { Kind: WorksheetValidationKind.List, ShowDropDown: true } rule) return;
                DismissOtherPanels();
                SetOpen(false);
                SetChooser(true);
                foreach (string text in rule.Choices) Available.Add(text);
            }, () => owner.CanEdit && _rule is { Kind: WorksheetValidationKind.List, ShowDropDown: true });
            ApplyChoice = new(Select, () => _choosing && _owner.CanEdit && SelectedChoice is not null);
            Save = new(Commit, () => CanWrite);
            Delete = new(Remove, () => CanWrite && _rule is not null);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand ToggleChooser { get; }
        public WorksCommand ApplyChoice { get; }
        public WorksCommand Save { get; }
        public WorksCommand Delete { get; }
        public bool IsOpen => _open;
        public bool IsChooserOpen => _choosing;
        public bool CanWrite => _owner.CanEdit && _sheet != Guid.Empty;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility ChooserVisibility => UiState.Visible(IsChooserOpen);
        public Visibility ChooseVisibility => UiState.Visible(ToggleChooser.CanExecute(null));
        public Visibility RemoveVisibility => UiState.Visible(_rule is not null);
        public Visibility PromptVisibility => UiState.Visible(InputPrompt.Length > 0);
        public Visibility ListVisibility => UiState.Visible(_kind == WorksheetValidationKind.List);
        public Visibility NumbersVisibility => UiState.Visible(_kind != WorksheetValidationKind.List);
        public Visibility SecondVisibility => UiState.Visible(UsesBounds);
        public string FirstLabel => UsesBounds ? "下限" : "比较值";
        public string ComparisonHint => _kind switch
        {
            WorksheetValidationKind.Date => "年-月-日",
            WorksheetValidationKind.Time => "时:分",
            _ => ""
        };
        public string Range => _range.ToString();
        public string ActiveCell => _anchor.ToString();
        public string InputPrompt => _rule is { ShowPrompt: true }
            ? string.Join("  ·  ", new[] { _rule.PromptTitle, _rule.Prompt }.Where(text => !string.IsNullOrWhiteSpace(text)))
            : "";
        public bool AllowBlank { get => _allowBlank; set => Set(ref _allowBlank, value); }
        public bool ShowDropDown { get => _showDropDown; set => Set(ref _showDropDown, value); }
        public string First { get => _first; set => Set(ref _first, value); }
        public string Second { get => _second; set => Set(ref _second, value); }
        public string ChoiceText { get => _choices; set => Set(ref _choices, value); }
        public string Prompt { get => _prompt; set => Set(ref _prompt, value); }
        public string Error { get => _error; set => Set(ref _error, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public ObservableCollection<string> Available { get; } = [];
        public string? SelectedChoice
        {
            get => _selectedChoice;
            set { if (Set(ref _selectedChoice, value)) ApplyChoice.Requery(); }
        }

        private bool UsesBounds => _comparison is WorksheetValidationOperator.Between or WorksheetValidationOperator.NotBetween;

        public int KindIndex
        {
            get => (int)_kind;
            set
            {
                if (!Enum.IsDefined((WorksheetValidationKind)value) || !Set(ref _kind, (WorksheetValidationKind)value)) return;
                Notify(nameof(ListVisibility));
                Notify(nameof(NumbersVisibility));
                Notify(nameof(ComparisonHint));
            }
        }

        public int ComparisonIndex
        {
            get => (int)_comparison;
            set
            {
                if (!Enum.IsDefined((WorksheetValidationOperator)value) || !Set(ref _comparison, (WorksheetValidationOperator)value)) return;
                Notify(nameof(SecondVisibility));
                Notify(nameof(FirstLabel));
            }
        }

        internal void Refresh(Worksheet sheet, CellAddress anchor, CellRange selection)
        {
            var rule = sheet.Validations.FirstOrDefault(item => item.Range.Contains(anchor));
            if (_sheet != sheet.Id || _anchor != anchor || _rule != rule)
                CloseChooser();
            Set(ref _anchor, anchor, nameof(ActiveCell));
            var range = rule?.Range ?? new CellRange(new CellAddress(selection.Top, selection.Left), new CellAddress(selection.Bottom, selection.Right));
            var system = _owner._workbook?.DateSystem ?? WorkbookDateSystem.Excel1900;
            if (_sheet == sheet.Id && _range == range && _rule == rule && _dateSystem == system) return;
            _sheet = sheet.Id;
            _range = range;
            _rule = rule;
            _dateSystem = system;
            KindIndex = (int)(rule?.Kind ?? WorksheetValidationKind.Whole);
            ComparisonIndex = (int)(rule?.Operator ?? WorksheetValidationOperator.Between);
            First = FormatBound(rule?.First);
            Second = FormatBound(rule?.Second);
            ChoiceText = rule is null ? "" : string.Join(Environment.NewLine, rule.Choices);
            AllowBlank = rule?.AllowBlank ?? true;
            ShowDropDown = rule?.ShowDropDown ?? true;
            Prompt = rule?.Prompt ?? "";
            Error = rule?.Error ?? "";
            Status = "";
            Notify(nameof(Range));
            Notify(nameof(InputPrompt));
            Notify(nameof(PromptVisibility));
            Notify(nameof(RemoveVisibility));
            UpdateCommands();
        }

        internal void UpdateCommands()
        {
            Notify(nameof(CanWrite));
            Notify(nameof(ChooseVisibility));
            Toggle.Requery();
            ToggleChooser.Requery();
            ApplyChoice.Requery();
            Save.Requery();
            Delete.Requery();
        }

        internal void Close()
        {
            SetOpen(false);
            CloseChooser();
        }

        private void DismissOtherPanels()
        {
            _owner._tools.SortOpen = false;
            _owner._tools.Names.Close();
            _owner._tools.Conditions.Close();
            _owner._tools.Filters.Close();
            _owner._tools.Tables.Close();
            _owner._tools.Print.Close();
            _owner._tools.Cleanup.Close();
            _owner._tools.Charts.Close();
            _owner._tools.Sparklines.Close();
            _owner._tools.Notes.Close();
            _owner._tools.Audit.Close();
            _owner._tools.Outline.Close();
        }

        private void SetOpen(bool value)
        {
            if (Set(ref _open, value, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        private void SetChooser(bool value)
        {
            if (!Set(ref _choosing, value, nameof(IsChooserOpen))) return;
            Notify(nameof(ChooserVisibility));
            ApplyChoice.Requery();
        }

        private void CloseChooser()
        {
            if (!_choosing) return;
            SetChooser(false);
            SelectedChoice = null;
            Available.Clear();
        }

        private void Select()
        {
            if (SelectedChoice is not { } text || !Available.Contains(text)) return;
            _owner.SetInput(_anchor, text, CellValueKind.Text);
            CloseChooser();
            _owner.Activate();
        }

        private void Commit()
        {
            _owner.CommitPendingInput();
            bool isList = _kind == WorksheetValidationKind.List;
            double? first = null, second = null;
            var choices = ImmutableArray<string>.Empty;
            if (isList)
            {
                choices = [.. ChoiceText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)];
                if (choices.IsEmpty)
                {
                    Status = "请逐行输入可选值。";
                    return;
                }
                if (_rule is { } baseline && baseline.Choices.SequenceEqual(choices)) choices = baseline.Choices;
            }
            else
            {
                first = ParseNumber(First);
                if (UsesBounds) second = ParseNumber(Second);
                if (first is null || UsesBounds && second is null)
                {
                    Status = "请输入有效的比较值。";
                    return;
                }
            }

            var current = _rule;
            var next = (current ?? new WorksheetValidation(Guid.NewGuid(), _range, _kind)) with
            {
                Kind = _kind, Operator = isList ? WorksheetValidationOperator.Between : _comparison,
                First = first, Second = second, Choices = choices, AllowBlank = AllowBlank,
                ShowDropDown = !isList || ShowDropDown,
                ShowPrompt = Prompt.Length > 0 || current is { ShowPrompt: true, PromptTitle.Length: > 0 },
                Prompt = Prompt.Length > 0 ? Prompt : null,
                Error = Error.Length > 0 ? Error : null
            };
            if (next == current || _owner.Execute(new SetWorksheetValidation(_sheet, next)))
                Status = "数据验证已保存。";
        }

        private void Remove()
        {
            if (_rule is { } current && _owner.Execute(new DeleteWorksheetValidation(_sheet, current.Id)))
                Status = "数据验证已清除。";
        }

        private CellNumberFormat BoundFormat => _kind switch
        {
            WorksheetValidationKind.Date => CellNumberFormat.Date,
            WorksheetValidationKind.Time => CellNumberFormat.Time,
            _ => CellNumberFormat.General
        };

        private string FormatBound(double? bound)
        {
            if (bound is not { } value) return "";
            var format = BoundFormat;
            bool useDate = (format == CellNumberFormat.Date && value >= 0 && value == Math.Truncate(value)) ||
                (format == CellNumberFormat.Time && value is >= 0 and < 1 && value == Math.Round(value * 86400) / 86400);
            if (useDate)
            {
                string text = FormulaValue.Numeric(value).Display(new CellStyle(NumberFormat: format), CultureInfo.CurrentCulture, _dateSystem);
                if (WorkbookCalendar.TryParseInput(text, format, _dateSystem, CultureInfo.CurrentCulture, out var verified) && verified == value)
                    return text;
            }
            return value.ToString(CultureInfo.CurrentCulture);
        }

        private double? ParseNumber(string text)
        {
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return value;
            return WorkbookCalendar.TryParseInput(text, BoundFormat, _dateSystem, CultureInfo.CurrentCulture, out value) ? value : null;
        }
    }
}
