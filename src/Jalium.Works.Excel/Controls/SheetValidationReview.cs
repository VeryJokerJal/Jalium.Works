using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private void SubmitValidatedInput(DocumentEdit edit, Action? afterCommit = null, DocumentSnapshot? source = null, bool groupEdit = false)
    {
        if (!CanEdit || Session is not { } session || ActiveSheet is null) return;
        if (!groupEdit && !RequireSingleWorksheet()) return;
        source ??= session.Snapshot;
        _tools.Validation.DismissReview(restoreFocus: false);
        try
        {
            if (session.Snapshot.Revision != source.Revision || session.Snapshot.Document.Id != source.Document.Id)
                throw new EditConflictException("工作表已更改，请重新检查输入。");
            var targets = edit.Targets;
            if (source.Document is WorkbookDocument book && book.Sheets.Any(sheet => targets.Contains(sheet.Id) &&
                sheet.Validations.Any(rule => rule.ShowError && rule.Alert != WorksheetValidationAlert.Stop)))
            {
                var issues = WorksheetValidationRules.Preview(book, edit);
                if (!issues.IsEmpty)
                {
                    _tools.Validation.ShowReview(session, source, edit, afterCommit, issues);
                    return;
                }
            }
            ApplyValidatedInput(session, source, edit, afterCommit);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Report?.Invoke(error.Message);
            SetStatus(error.Message);
        }
    }

    private void ApplyValidatedInput(DocumentSession session, DocumentSnapshot source, DocumentEdit edit, Action? afterCommit)
    {
        if (!CanEdit || !ReferenceEquals(Session, session)) return;
        try
        {
            if (session.Execute(EditCommand.Create(source, edit, "Desktop")).Changed) afterCommit?.Invoke();
        }
        catch (WorksheetValidationException exception)
        {
            var sheet = exception.SheetId is { } id && source.Document is WorkbookDocument workbook
                ? workbook.Sheets.FirstOrDefault(item => item.Id == id) : ActiveSheet;
            var rule = sheet?.Validations.FirstOrDefault(item => item.Id == exception.RuleId);
            string detail = HasSheetGroup && sheet is not null ? $"「{sheet.Name}」 · {exception.Message}" : exception.Message;
            _tools.Validation.ShowRejected(rule?.ErrorTitle, detail);
        }
    }

    private sealed partial class ValidationTools
    {
        private readonly LatestUiRequest _validationAudit = new();
        private PendingEdit? _pending;
        private string _reviewTitle = "", _reviewDetails = "", _circleStatus = "";
        private bool _showCircles;

        public WorksCommand AcceptReview { get; }
        public WorksCommand CancelReview { get; }
        public WorksCommand ToggleCircles { get; }
        public Visibility ReviewVisibility => UiState.Visible(_reviewTitle.Length > 0);
        public Visibility AcceptReviewVisibility => UiState.Visible(_pending is not null);
        public string ReviewTitle => _reviewTitle;
        public string ReviewDetails => _reviewDetails;
        public bool CirclesVisible => _showCircles;
        public string CircleStatus => _circleStatus;
        public Visibility CircleStatusVisibility => UiState.Visible(_circleStatus.Length > 0);

        internal void Dispose() => _validationAudit.Dispose();

        internal void RefreshRevision(DocumentSnapshot snapshot)
        {
            CloseChooser();
            if (_pending is { } pending && pending.Source.Revision != snapshot.Revision) DismissReview(restoreFocus: false);
            if (_showCircles) _ = AuditCirclesAsync(snapshot);
        }

        internal void ResetValidationCircles()
        {
            _validationAudit.Cancel();
            Set(ref _showCircles, false, nameof(CirclesVisible));
            SetCircleStatus("");
            _owner._grid?.SetValidationMarks([]);
        }

        private void ToggleValidationCircles()
        {
            if (_showCircles) { ResetValidationCircles(); return; }
            if (_owner.Session is not { } session) return;
            Set(ref _showCircles, true, nameof(CirclesVisible));
            _ = AuditCirclesAsync(session.Snapshot);
        }

        private async Task AuditCirclesAsync(DocumentSnapshot snapshot)
        {
            using var request = _validationAudit.Begin();
            if (request is null || snapshot.Document is not WorkbookDocument book || _owner.ActiveSheet is not { } sheet) return;
            _owner._grid?.SetValidationMarks([]);
            SetCircleStatus("正在检查工作表的验证规则…");
            try
            {
                var audit = await Task.Run(() => new WorkbookCalculation(book).AuditValidation(sheet.Id, cancellationToken: request.Token),
                    request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (_owner.ActiveSheet?.Id != sheet.Id || _owner.Session?.Snapshot != snapshot || !_showCircles) return;
                    _owner._grid?.SetValidationMarks(audit.Issues.Select(issue => issue.Address));
                    SetCircleStatus(audit.Issues.Length == 0 ? "已有内容均通过数据验证。" :
                        audit.HasMore ? $"已圈释前 {audit.Issues.Length:N0} 个无效值。" : $"已圈释 {audit.Issues.Length:N0} 个无效值。");
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => SetCircleStatus(error.Message)).ConfigureAwait(false);
            }
        }

        private void SetCircleStatus(string text)
        {
            if (Set(ref _circleStatus, text, nameof(CircleStatus))) Notify(nameof(CircleStatusVisibility));
        }

        internal void ShowReview(DocumentSession session, DocumentSnapshot source, DocumentEdit edit, Action? afterCommit,
            ImmutableArray<WorksheetValidationIssue> issues)
        {
            var stop = issues.FirstOrDefault(issue => issue.Alert == WorksheetValidationAlert.Stop);
            var issue = stop ?? issues.FirstOrDefault(item => item.Alert == WorksheetValidationAlert.Warning) ?? issues[0];
            _pending = stop is null ? new(session, source, edit, afterCommit) : null;
            var sheets = (source.Document as WorkbookDocument)?.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
            bool showSheets = _owner.HasSheetGroup || issues.Any(item => item.SheetId != _owner._selectedSheet);
            string cells = string.Join("、", issues.Select(item => showSheets && sheets?.GetValueOrDefault(item.SheetId) is { } sheet
                ? $"{sheet} {item.Address}" : item.Address.ToString()).Distinct().Take(5));
            string address = issues.Length > 5 ? $"{cells} 等 {issues.Length:N0} 项" : cells;
            string details = issue.CalculationError is { } error ? $"{issue.Message}（{error}）" : issue.Message;
            string fallback = stop is not null ? "输入未通过验证" :
                issue.Alert == WorksheetValidationAlert.Warning ? "检查工作表输入" : "数据验证提示";
            Show(string.IsNullOrWhiteSpace(issue.Title) ? fallback : issue.Title, $"{address} · {details}");
        }

        internal void ShowRejected(string? title, string detail)
        {
            _pending = null;
            Show(string.IsNullOrWhiteSpace(title) ? "输入未通过验证" : title, detail);
        }

        private void Show(string title, string detail)
        {
            Set(ref _reviewTitle, title, nameof(ReviewTitle));
            Set(ref _reviewDetails, detail, nameof(ReviewDetails));
            Notify(nameof(ReviewVisibility)); Notify(nameof(AcceptReviewVisibility));
            AcceptReview.Requery(); CancelReview.Requery();
        }

        private void DismissReview() => DismissReview(restoreFocus: true);

        internal void DismissReview(bool restoreFocus = false)
        {
            if (_reviewTitle.Length == 0) return;
            _pending = null;
            Show("", "");
            if (restoreFocus) _owner.Activate();
        }

        private void CommitReview()
        {
            if (_pending is not { } pending) return;
            DismissReview(restoreFocus: false);
            try { _owner.ApplyValidatedInput(pending.Session, pending.Source, pending.Edit, pending.AfterCommit); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _owner.SetStatus(error.Message);
                _owner.Report?.Invoke(error.Message);
            }
            _owner.Activate();
        }

        private sealed record PendingEdit(DocumentSession Session, DocumentSnapshot Source, DocumentEdit Edit, Action? AfterCommit);
    }
}
