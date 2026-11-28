using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordTables
{
    private sealed class TableFormulaTools : Bindable
    {
        private readonly WordTables _owner;
        private readonly Action _closeOtherTools;
        private TextTableSlot? _target;
        private string? _code;
        private bool _open, _canAuthor, _hasFormula;
        private string _address = "", _formula = "", _numberPicture = "", _result = "", _hint = "";

        internal TableFormulaTools(WordTables owner, Action closeOtherTools)
        {
            _owner = owner;
            _closeOtherTools = closeOtherTools;
            ToggleCommand = new(Toggle, () => owner.Current is not null);
            SumAboveCommand = new(() => Formula = "=SUM(ABOVE)", () => CanAuthor && _target is { Range.Top: > 0 });
            SumLeftCommand = new(() => Formula = "=SUM(LEFT)", () => CanAuthor && _target is { Range.Left: > 0 });
            ApplyCommand = new(() => Commit(remove: false), () => CanAuthor && !string.IsNullOrWhiteSpace(Formula));
            RemoveCommand = new(() => Commit(remove: true), () => CanAuthor && _hasFormula);
            UpdateCommand = new(
                () =>
                {
                    _owner.Commit();
                    if (_owner._editor?.Execute(new RefreshTextTableFormulas()) == true)
                        _owner._editor.Report?.Invoke("已更新表格公式。");
                },
                () => _owner.CanEdit && _owner._document?.EditingProtection?.IsActive != true && _owner.Current is not null);
        }

        public WorksCommand ToggleCommand { get; }
        public WorksCommand SumAboveCommand { get; }
        public WorksCommand SumLeftCommand { get; }
        public WorksCommand ApplyCommand { get; }
        public WorksCommand RemoveCommand { get; }
        public WorksCommand UpdateCommand { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool CanAuthor => _canAuthor;
        public string Address => _address;
        public string Result => _result;
        public string Hint => _hint;
        public Visibility ResultVisibility => UiState.Visible(_hasFormula);
        public Visibility HintVisibility => UiState.Visible(_hint.Length != 0);

        public string Formula
        {
            get => _formula;
            set { if (Set(ref _formula, value ?? "")) ApplyCommand.Requery(); }
        }

        public string NumberPicture
        {
            get => _numberPicture;
            set => Set(ref _numberPicture, value ?? "");
        }

        internal void Close() => SetOpen(false);

        internal void Refresh()
        {
            ToggleCommand.Requery();
            if (!IsOpen) return;
            if (_owner.Current is not { } table || _owner._document is not { } document)
            {
                Close();
                return;
            }

            var previous = _target;
            _target = _owner._grid is { } grid && _owner.SelectedCellCount == _owner.ActiveMergeCount
                ? new TextTableGrid(table).Resolve(grid.Anchor) : null;
            var paragraph = _target?.Cell.Paragraphs[0];
            var field = paragraph?.Fields.FirstOrDefault(field => TextTableFormulaCode.IsFormula(field.Definition));
            string? code = field?.Definition.Code;
            bool writable = _owner.CanEdit && document.EditingProtection?.IsActive != true;
            bool editable = _target is { } target && SetTextTableFormula.TryTarget(document, target.Cell, out _, out _);
            if (previous?.Cell.Id != _target?.Cell.Id || !string.Equals(_code, code, StringComparison.Ordinal))
            {
                var parsed = field is null ? null : TextTableFormulaCode.Parse(field.Definition,
                    TextTableFormulaCalculation.Culture(document, paragraph!));
                Formula = parsed?.Formula ?? code?.Trim() ?? "";
                NumberPicture = parsed?.NumberPicture ?? "";
                _code = code;
            }

            Set(ref _address, _target?.Range.Start.ToString() ?? "", nameof(Address));
            Set(ref _canAuthor, writable && editable, nameof(CanAuthor));
            if (Set(ref _hasFormula, field is not null, nameof(ResultVisibility))) RemoveCommand.Requery();
            Set(ref _result, field is null ? "" : paragraph!.Text.Substring(field.Start, field.Length), nameof(Result));
            string hint = _target is null ? "请选择一个单元格。" :
                field?.Definition.Locked == true ? "此公式域已锁定。" :
                !writable ? "当前文档处于只读或编辑保护状态。" :
                !editable ? "请选择空单元格或仅包含一个公式的单元格。" : "";
            if (Set(ref _hint, hint, nameof(Hint))) Notify(nameof(HintVisibility));
            SumAboveCommand.Requery(); SumLeftCommand.Requery();
            ApplyCommand.Requery(); RemoveCommand.Requery(); UpdateCommand.Requery();
        }

        private void Toggle()
        {
            if (!IsOpen)
            {
                _owner.Commit();
                _closeOtherTools();
            }
            SetOpen(!IsOpen);
        }

        private void SetOpen(bool open)
        {
            if (!Set(ref _open, open, nameof(IsOpen))) return;
            _target = null;
            _code = null;
            if (open) Refresh();
            Notify(nameof(Visibility));
        }

        private void Commit(bool remove)
        {
            _owner.Commit();
            if (!CanAuthor || _owner.Current is not { } table || _target is not { } target) return;
            var edit = new SetTextTableFormula(table.Id, target.Range.Start, remove ? null : Formula, NumberPicture);
            if (_owner._editor?.Execute(edit) == true)
                _owner._editor.Report?.Invoke(remove ? "已保留结果并移除公式。" : "已应用表格公式。");
        }
    }
}
