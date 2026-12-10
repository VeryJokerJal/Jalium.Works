using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private bool _showingMergePreview;

    private void OpenMergedPageView(WordMergePreview preview)
    {
        if (_pageView is not { } pageView || preview.Document is not { } document || IsPageViewOpen) return;
        _tools.Statistics.Close(restoreFocus: false);
        _showingMergePreview = true;
        SetPageViewOpen(true);
        pageView.SetSnapshot(new DocumentSnapshot(0, document));
        pageView.Focus();
        _tools.Refresh();
    }

    private sealed class MailMergeTools : Bindable
    {
        private readonly WordEditor _owner;
        private readonly LatestUiRequest _request = new();
        private ImmutableArray<TextCustomXmlItem> _lastStores;
        private WordMergeSource? _source;
        private TextDocument? _document;
        private WordMergePreview? _preview;
        private bool _open, _busy, _allowLoss;
        private int _row, _field, _group, _mode, _pageLayout;
        private string _sheet = "", _compare = "", _yes = "", _no = "", _result = "", _message = "";

        internal MailMergeTools(WordEditor owner)
        {
            _owner = owner;
            Toggle = new(() => { if (_open) Close(); else Open(); }, () => _owner.Session is not null);
            Load = new(() => _ = ChooseSource(), () => CanBind);
            SetGroup = new(ApplyGroup, () => CanBind && _source is not null && _group >= 0 && _group <= _source.Columns.Length);
            Insert = new(InsertField, () => CanBind && _source is not null && _field >= 0 && _field < _source.Columns.Length);
            Previous = new(() => Move(-1), () => !_busy && _source is not null && _row > 0);
            Next = new(() => Move(1), () => !_busy && _source is not null && _row < _source.Rows.Length - 1);
            PreviewCommand = new(() => Sample(), () => !_busy && _source is not null);
            OpenPage = new(() => { if (_preview is { } preview) _owner.OpenMergedPageView(preview); },
                () => !_busy && !_owner.IsPageViewOpen && _preview?.Document is not null);
            Export = new(() => _ = ExportDocuments(), () => !_busy && _source is not null && (!HasSourceLoss || AllowLoss));
        }

        public WorksCommand Toggle { get; }
        public WorksCommand Load { get; }
        public WorksCommand SetGroup { get; }
        public WorksCommand Insert { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand PreviewCommand { get; }
        public WorksCommand OpenPage { get; }
        public WorksCommand Export { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility DataVisibility => UiState.Visible(_source is not null);
        public Visibility ConditionVisibility => UiState.Visible(ModeIndex > 0);
        public Visibility ComparisonVisibility => UiState.Visible(ModeIndex is 1 or 2);
        public Visibility PreviewVisibility => UiState.Visible(Result.Length > 0);
        public Visibility StatusVisibility => UiState.Visible(Message.Length > 0);
        public Visibility LossVisibility => UiState.Visible(HasSourceLoss);
        public bool CanBind => _owner.CanEdit && !_busy && _document?.EditingProtection?.IsActive != true && _document?.TrackTextRevisions != true;
        public bool IsSourceReadOnly => !CanBind;
        public IReadOnlyList<string> Fields => _source?.Columns.ToArray() ?? [];
        public IReadOnlyList<string> Groups => _source is null ? [] : ["不分组", .. _source.Columns];
        public string SourceLabel => _source is null ? "尚未绑定数据" :
            _source.Sheet is { Length: > 0 } sheet ? $"{_source.Name} · {sheet}" : _source.Name;
        public string SourceDetail => _source is null ? "首行为列名，支持 CSV、TSV 和 XLSX。" :
            $"{_source.Rows.Length} 条记录 · 数据副本随模板保存";
        public string PositionLabel => _source is not null ? $"{_row + 1} / {_source.Rows.Length} · 数据行 {_source.Rows[_row].SourceRow}" : "";
        public string Worksheet { get => _sheet; set => Set(ref _sheet, value ?? ""); }
        public string Compare { get => _compare; set => Set(ref _compare, value ?? ""); }
        public string WhenTrue { get => _yes; set => Set(ref _yes, value ?? ""); }
        public string WhenFalse { get => _no; set => Set(ref _no, value ?? ""); }
        public string Result => _result;
        public string Message => _message;
        public int FieldIndex { get => _field; set { if (Set(ref _field, value)) Insert.Requery(); } }
        public int GroupIndex { get => _group; set { if (Set(ref _group, value)) SetGroup.Requery(); } }
        public int PageLayoutIndex { get => _pageLayout; set { if (Set(ref _pageLayout, value)) SetGroup.Requery(); } }
        public int ModeIndex
        {
            get => _mode;
            set { if (Set(ref _mode, value)) { Notify(nameof(ConditionVisibility)); Notify(nameof(ComparisonVisibility)); } }
        }
        public bool AllowLoss { get => _allowLoss; set { if (Set(ref _allowLoss, value)) Export.Requery(); } }
        private bool HasSourceLoss => _owner.Session?.Notices.Any(notice => notice.Impact == CompatibilityImpact.PotentialLoss) == true;

        internal void Refresh(TextDocument document)
        {
            if (_document == document) return;
            bool changedSession = _document?.Id != document.Id;
            _document = document;
            _preview = null;
            SetResult("");
            if (changedSession || _lastStores != document.CustomXmlItems)
            {
                _lastStores = document.CustomXmlItems;
                int previousRow = _row;
                _source = null;
                try { _source = WordSdk.ReadMergeSource(document); }
                catch (InvalidDataException error) { SetMessage(error.Message); }
                _row = _source is { } source ? Math.Clamp(previousRow, 0, source.Rows.Length - 1) : 0;
                Notify(nameof(Fields)); Notify(nameof(Groups)); Notify(nameof(SourceLabel)); Notify(nameof(SourceDetail)); Notify(nameof(DataVisibility));
                FieldIndex = 0;
                GroupIndex = _source is { GroupBy: { } group } data
                    ? DocumentValidation.FindIndex(data.Columns, column => column.Equals(group, StringComparison.OrdinalIgnoreCase)) + 1 : 0;
                PageLayoutIndex = (int)(_source?.PageLayout ?? WordMergePageLayout.Template);
            }
            if (changedSession)
            {
                _row = 0;
                AllowLoss = false;
                Worksheet = "";
            }
            Notify(nameof(PositionLabel)); Notify(nameof(LossVisibility));
            Requery();
        }

        internal void Requery()
        {
            Notify(nameof(CanBind)); Notify(nameof(IsSourceReadOnly));
            Toggle.Requery(); Load.Requery(); SetGroup.Requery(); Insert.Requery(); Previous.Requery(); Next.Requery(); PreviewCommand.Requery();
            OpenPage.Requery(); Export.Requery();
        }

        internal void Close()
        {
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        internal void ChangeSession()
        {
            Close();
            _request.Cancel();
            _document = null;
            _preview = null;
            _source = null;
            _busy = false;
            SetResult("");
            SetMessage("");
        }

        internal void Dispose() => _request.Dispose();

        private void Open()
        {
            _owner.CommitPendingInput();
            if (_owner.Session?.Snapshot.Document is not TextDocument document) return;
            var tools = _owner._tools;
            if (!tools.PageBands.Close() || !tools.Pictures.Close()) return;
            tools.Mailing.Close();
            tools.Navigation.Close(); tools.Sections.Close(); tools.Equations.Close(); tools.ContentControls.Close(); tools.Protection.Close();
            tools.TablesVisible = false;
            _owner.CloseReferences();
            Refresh(document);
            if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
            if (_source is not null) Sample();
        }

        private async Task ChooseSource()
        {
            if (_owner.Session is not { } session || Window.GetWindow(_owner) is not { } window) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择合并数据源", Filter = $"合并数据|*.csv;*.tsv;{WorkbookPackageFormat.OpenFilePatterns}" };
            if (dialog.ShowDialog(window) != true) return;
            var snapshot = session.Snapshot;
            using var request = _request.Begin();
            if (request is null) return;
            SetBusy(true, "正在读取数据源…");
            try
            {
                var source = await WordSdk.ReadMailMergeSourceAsync(dialog.FileName,
                    string.IsNullOrWhiteSpace(Worksheet) ? null : Worksheet.Trim(), request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (!ReferenceEquals(_owner.Session, session) || session.Snapshot.Revision != snapshot.Revision)
                    { SetMessage("模板已更改，请重新选择数据源。"); return; }
                    if (snapshot.Document is TextDocument document && _owner.Execute(new SetTextCustomXmlItem(WordSdk.MakeMergeSourceItem(document, source))))
                        SetMessage($"已绑定 {source.Rows.Length} 条记录。");
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) { await UiState.PublishAsync(_owner.Dispatcher, request, () => SetMessage(error.Message)).ConfigureAwait(false); }
            finally { await UiState.PublishAsync(_owner.Dispatcher, request, () => SetBusy(false)).ConfigureAwait(false); }
        }

        private void ApplyGroup()
        {
            if (_source is not { } source || _document is not { } document || GroupIndex < 0 || GroupIndex > source.Columns.Length) return;
            try
            {
                string? group = GroupIndex == 0 ? null : source.Columns[GroupIndex - 1];
                var layout = (WordMergePageLayout)PageLayoutIndex;
                if (group == source.GroupBy && layout == source.PageLayout) return;
                if (_owner.Execute(new SetTextCustomXmlItem(WordSdk.MakeMergeSourceItem(document,
                    source with { GroupBy = group, PageLayout = layout })))) Sample();
            }
            catch (Exception error) { SetMessage(error.Message); }
        }

        private void InsertField()
        {
            _owner.CommitPendingInput();
            if (_document is not { } document || _source is not { } source || FieldIndex < 0 || FieldIndex >= source.Columns.Length ||
                _owner.ReadNavigationRange(document) is not { } position) return;
            try
            {
                WordMergeCondition? condition = ModeIndex switch
                {
                    1 => new(WordMergeTest.Equal, Compare, WhenTrue, WhenFalse),
                    2 => new(WordMergeTest.NotEqual, Compare, WhenTrue, WhenFalse),
                    3 => new(WordMergeTest.Blank, "", WhenTrue, WhenFalse),
                    4 => new(WordMergeTest.NotBlank, "", WhenTrue, WhenFalse),
                    _ => null
                };
                string column = source.Columns[FieldIndex];
                if (_owner.Execute(WordSdk.MakeMailMergeFieldEdit(document, position.ParagraphId, position.Start, new(column, condition))))
                {
                    _owner.NavigateTo(position.ParagraphId, position.Start + column.Length + 2, 0);
                    Sample();
                }
            }
            catch (Exception error) { SetMessage(error.Message); }
        }

        private void Move(int delta)
        {
            if (_source is not { } source) return;
            _row = Math.Clamp(_row + delta, 0, source.Rows.Length - 1);
            Notify(nameof(PositionLabel));
            Sample();
        }

        private void Sample()
        {
            if (_document is not { } document || _source is not { } source) return;
            try
            {
                _preview = WordSdk.PreviewMailMerge(document, source.Rows[_row].SourceRow);
                if (_preview.Document is not { } merged)
                {
                    SetResult("");
                    SetMessage(Describe(_preview.Problems));
                    return;
                }
                string text = string.Join("\n", TextComments.Paragraphs(merged).Select(paragraph => string.Concat(
                    paragraph.Runs.Select(run => run.ContentControl?.DisplayText() ?? run.Text))));
                SetResult(text.Length > 1000 ? text[..(char.IsHighSurrogate(text[999]) ? 999 : 1000)] + "…" : text);
                SetMessage(_preview.Group is { } group ? $"分组 · {group}" : "");
            }
            catch (Exception error) { _preview = null; SetResult(""); SetMessage(error.Message); }
            finally { Requery(); }
        }

        private async Task ExportDocuments()
        {
            _owner.CommitPendingInput();
            if (_document is not { } document || Window.GetWindow(_owner) is not { } window) return;
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择合并结果的输出文件夹" };
            if (dialog.ShowDialog(window) != true) return;
            using var request = _request.Begin();
            if (request is null) return;
            SetBusy(true, "正在生成独立文档…");
            try
            {
                var result = await WordSdk.ExportMailMergeAsync(document, dialog.FolderName, DocumentFormat.Docx, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () => SetMessage(
                    $"已生成 {result.Files.Length} 份文档。" + (result.Problems.IsEmpty ? "" : "\n" + Describe(result.Problems)))).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) { await UiState.PublishAsync(_owner.Dispatcher, request, () => SetMessage(error.Message)).ConfigureAwait(false); }
            finally { await UiState.PublishAsync(_owner.Dispatcher, request, () => SetBusy(false)).ConfigureAwait(false); }
        }

        private void SetResult(string value) { if (Set(ref _result, value, nameof(Result))) Notify(nameof(PreviewVisibility)); }
        private void SetMessage(string value) { if (Set(ref _message, value, nameof(Message))) Notify(nameof(StatusVisibility)); }
        private void SetBusy(bool value, string? message = null)
        {
            _busy = value;
            if (message is not null) SetMessage(message);
            Requery();
        }

        private static string Describe(ImmutableArray<WordMergeProblem> issues) => string.Join("\n",
            issues.Select(issue => $"第 {issue.SourceRow} 行{(issue.Column is { } column ? $" · {column}" : "")}：{issue.Message}"));
    }
}
