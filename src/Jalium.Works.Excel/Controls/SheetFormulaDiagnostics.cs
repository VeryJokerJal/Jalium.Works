using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class SheetTools
    {
        public FormulaDiagnosticView FormulaDiagnostic { get; }
    }

    private sealed class FormulaDiagnosticView : Bindable
    {
        private bool _canKeep;

        internal FormulaDiagnosticView(ExcelEditor owner)
        {
            Locate = new(owner.LocateFormulaError);
            Keep = new(() =>
            {
                if (_canKeep && owner.CommitCellDraft(keepFormula: true)) owner.Activate();
            });
        }

        internal WorksheetFormulaDiagnostic? Issue { get; private set; }
        public WorksCommand Locate { get; }
        public WorksCommand Keep { get; }
        public Visibility Visibility => UiState.Visible(Issue is not null);
        public Visibility KeepVisibility => UiState.Visible(_canKeep);
        public string Position { get; private set; } = "";
        public string Message => Issue?.Message ?? "";
        public string Description => $"{Position} · {Message}";

        internal void Show(string text, WorksheetFormulaDiagnostic? issue, bool canKeep = false)
        {
            if (issue is null && Issue is null) return;
            Issue = issue;
            _canKeep = canKeep && issue is not null;
            Position = issue is null ? "" : issue.Start == text.Length ? "公式末尾" :
                $"第 {new StringInfo(text[..issue.Start]).LengthInTextElements + 1} 个字符";
            Notify(nameof(Position));
            Notify(nameof(Message));
            Notify(nameof(Description));
            Notify(nameof(KeepVisibility));
            Notify(nameof(Visibility));
        }
    }

    // Leave parameter help in place until the first commit attempt, then update the issue as the user repairs it.
    private bool ReviewFormula(bool submitting = false)
    {
        var view = _tools.FormulaDiagnostic;
        var draft = _cellDraft;
        if (draft is not null && !submitting && view.Issue is null) return false;
        string text = draft?.Buffer.Text ?? _formulaSource;
        if (!_formulaReadOnly && !HasComposition && text.StartsWith('=') && ActiveSheet is { } sheet &&
            _formulaTarget is { } target && target.Sheet == sheet.Id && WorksheetProtectionPolicy.CanShowFormula(sheet, target.Address))
        {
            var cell = sheet.Cells.GetValueOrDefault(target.Address);
            bool changed = draft is not null && text != draft.Original;
            bool isFormula = changed ? cell?.Style is not ({ NumberFormatCode: "@" } or { BuiltInNumberFormatId: 49 })
                : cell?.IsFormula == true;
            var style = draft?.ReferenceStyle ?? ReferenceStyle;
            if (isFormula && ExcelSdk.DiagnoseFormula(text, FormulaLocale, style, target.Address) is { } issue)
            {
                bool canKeep = changed && style == WorkbookReferenceStyle.A1 && FormulaLocale != WorksheetFormulaLocale.DeDe;
                view.Show(text, issue, canKeep);
                _tools.FormulaHint.Update(null);
                return true;
            }
        }
        view.Show("", null);
        return false;
    }

    private void LocateFormulaError()
    {
        if (_formulaBox is not { IsReadOnly: false } field || HasComposition || !ReviewFormula() ||
            _tools.FormulaDiagnostic.Issue is not { } issue || field.Text != (_cellDraft?.Buffer.Text ?? _formulaSource))
            return;
        if (!field.Focus()) return;
        field.Select(issue.Start, issue.Length);
        if (_cellDraft is not null) CaptureFormulaDraft();
    }
}
