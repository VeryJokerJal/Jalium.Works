using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    /// <summary>Identifies the visibility of the document font dialog in the editor template.</summary>
    public static readonly DependencyProperty DocumentFontVisibilityProperty = DependencyProperty.Register(
        nameof(DocumentFontVisibility), typeof(Visibility), typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));

    /// <summary>Gets the visibility of the document font dialog.</summary>
    public Visibility DocumentFontVisibility
    {
        get => (Visibility)GetValue(DocumentFontVisibilityProperty)!;
        private set => SetValue(DocumentFontVisibilityProperty, value);
    }

    private sealed class DocumentFontTools : Bindable, IDisposable
    {
        private readonly WordEditor _owner;
        private readonly LatestUiRequest _comparison = new(), _import = new();
        private DocumentSnapshot? _snapshot;
        private TextFontTable? _table;
        private TextDocumentFont[] _families = [];
        private string _diagnostics = "";
        private bool _comparing, _reading;
        private int _selection = -1;
        private string _family = "", _alternate = "", _status = "";
        private WordFontComparison? _result;

        internal DocumentFontTools(WordEditor owner)
        {
            _owner = owner;
            Open = new(Show, () => owner.Session is not null && !owner._showingMergePreview);
            Dismiss = new(() => Close(restoreFocus: true));
            Inspect = new(() => _ = CompareAsync(), () => IsOpen && !_comparing);
            Embed = new(() => _ = EmbedAsync(), () => CanModify);
            Remove = new(RemoveSelected, () => CanModify && Selected?.Faces.IsEmpty == false);
            SaveRule = new(WriteRule, () => CanModify && TextFontTable.ValidFamily(Family.Trim()));
            ShowPage = new(() =>
            {
                Close();
                owner.OpenPageView();
            }, () => owner._pageView is not null && owner.Session is not null);
        }

        public WorksCommand Open { get; }
        public WorksCommand Dismiss { get; }
        public WorksCommand Inspect { get; }
        public WorksCommand Embed { get; }
        public WorksCommand Remove { get; }
        public WorksCommand SaveRule { get; }
        public WorksCommand ShowPage { get; }

        public bool IsOpen
        {
            get => _owner.DocumentFontVisibility == Jalium.UI.Visibility.Visible;
            private set
            {
                if (IsOpen == value) return;
                _owner.DocumentFontVisibility = UiState.Visible(value);
                Notify(nameof(IsOpen));
                Notify(nameof(Visibility));
            }
        }
        public Visibility Visibility => _owner.DocumentFontVisibility;
        public Visibility NoFonts => UiState.Visible(_families.Length == 0);
        public Visibility HasFonts => UiState.Visible(_families.Length != 0);
        public bool CanModify => IsOpen && !_reading && _owner.Session is { IsReadOnly: false } session &&
            session.Snapshot.Document is TextDocument { EditingProtection: not { IsActive: true } };
        public IEnumerable<string> FamilyLabels => _families.Select(font =>
            font.Family + (font.Faces.Length == 0 ? "" : $"  ·  {font.Faces.Length} 个字形样式") +
            (font.AlternateName is { } alternate ? $"  →  {alternate}" : ""));
        public string Diagnostics => _diagnostics;
        public Visibility DiagnosticsVisibility => UiState.Visible(_diagnostics.Length != 0);
        public string Family { get => _family; set { if (Set(ref _family, value)) SaveRule.Requery(); } }
        public string Alternate { get => _alternate; set => Set(ref _alternate, value); }
        public int Selection
        {
            get => _selection;
            set
            {
                if (!Set(ref _selection, value)) return;
                if (Selected is { } font) { Family = font.Family; Alternate = font.AlternateName ?? ""; }
                Remove.Requery();
            }
        }
        private TextDocumentFont? Selected => _selection >= 0 && _selection < _families.Length ? _families[_selection] : null;
        public string Status
        {
            get => _status;
            private set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); }
        }
        public Visibility StatusVisibility => UiState.Visible(Status.Length != 0);
        public Visibility ResultVisibility => UiState.Visible(_result is not null);
        public string SystemPages => _result?.SystemFonts.PageCount.ToString("N0") ?? "";
        public string DocumentPages => _result?.DocumentFonts.PageCount.ToString("N0") ?? "";
        public string CompareLabel => _comparing ? "正在分页…" : "运行对照";
        public string Changes => _result switch
        {
            null => "",
            { PageChanges.IsEmpty: true, PageComparisonComplete: true } => "段落起止页未变化",
            { PageChanges.IsEmpty: true } => "已检查的段落起止页未变化",
            { } result => $"{result.PageChanges.Select(change => change.ParagraphId).Distinct().Count():N0} 个段落的起止页发生变化" +
                (result.PageComparisonComplete ? "" : "（已抽查前 4,096 个段落）")
        };
        public string DiagnosticSummary => _result switch
        {
            null => "",
            { DocumentFonts.DiagnosticsComplete: false } => "字体与字形诊断（部分结果）",
            _ when _diagnostics.Length == 0 => "未发现字体替换或缺字",
            _ => "字体与字形诊断"
        };

        private void Show()
        {
            if (IsOpen || _owner.Session?.Snapshot is not { Document: TextDocument } snapshot) return;
            _owner._tools.Statistics.Close(restoreFocus: false);
            IsOpen = true;
            Refresh(snapshot);
            Requery();
            if (_owner.GetTemplateChild("PART_FontDismiss") is FrameworkElement close) close.Focus();
            _ = CompareAsync();
        }

        internal void Refresh(DocumentSnapshot snapshot)
        {
            if (!IsOpen || snapshot == _snapshot || snapshot.Document is not TextDocument document) return;
            _snapshot = snapshot;
            _comparison.Cancel();
            SetComparing(false);
            SetResult(null);
            if (!ReferenceEquals(_table, document.FontTable))
            {
                var previous = Selected?.Family;
                _table = document.FontTable;
                _families = (_table?.Families ?? []).OrderBy(font => font.Family, StringComparer.CurrentCultureIgnoreCase).ToArray();
                _selection = -1;
                Notify(nameof(FamilyLabels));
                Notify(nameof(HasFonts));
                Notify(nameof(NoFonts));
                Select(previous ?? _families.FirstOrDefault()?.Family);
            }
            Requery();
        }

        internal void Close(bool restoreFocus = false)
        {
            if (!IsOpen) return;
            IsOpen = false;
            _comparison.Cancel();
            _import.Cancel();
            _snapshot = null;
            _table = null;
            _families = [];
            Selection = -1;
            Family = Alternate = Status = "";
            _reading = false;
            SetComparing(false);
            SetResult(null);
            Notify(nameof(FamilyLabels));
            Notify(nameof(HasFonts));
            Notify(nameof(NoFonts));
            Requery();
            if (!restoreFocus) return;
            if (_owner.GetTemplateChild("PART_FontOpen") is FrameworkElement open && open.IsVisible) open.Focus();
            else if (_owner.IsPageViewOpen) _owner._pageView?.Focus();
            else _owner._editor?.Focus();
        }

        internal void Requery()
        {
            Notify(nameof(CanModify));
            Open.Requery(); Inspect.Requery(); Embed.Requery(); Remove.Requery(); SaveRule.Requery(); ShowPage.Requery();
        }

        public void Dispose()
        {
            Close();
            _comparison.Dispose();
            _import.Dispose();
        }

        private void Select(string? name)
        {
            Selection = Array.FindIndex(_families, font => string.Equals(font.Family, name, StringComparison.OrdinalIgnoreCase));
            // Keep the control in sync when changing the collection reset its selected index.
            Notify(nameof(Selection));
        }

        private void WriteRule()
        {
            string family = Family, alternate = Alternate;
            if (Apply(document => WordSdk.PrepareFontSubstitution(document, family, alternate),
                string.IsNullOrWhiteSpace(alternate) ? "已清除替换规则" : "已保存替换规则"))
                Select(family.Trim());
        }

        private void RemoveSelected()
        {
            if (Selected?.Family is { } name)
                Apply(document => WordSdk.PrepareFontRemoval(document, name, style: null), "已移除该字体的嵌入字形");
        }

        private bool Apply(Func<TextDocument, SetTextFontTable> edit, string status)
        {
            if (!CanModify || _owner.Session is not { } session || _snapshot is not { Document: TextDocument document } snapshot) return false;
            try
            {
                var command = new EditCommand(Guid.NewGuid(), document.Id, snapshot.Revision, "Word", edit(document), "Desktop");
                if (!session.Execute(command).Changed) { Status = "当前设置已生效"; return false; }
                Refresh(session.Snapshot);
                Status = status;
                _ = CompareAsync();
                return true;
            }
            catch (Exception error) { Status = error.Message; return false; }
        }

        private async Task EmbedAsync()
        {
            if (!CanModify || _owner.Session is not { } session || _snapshot is not { } snapshot ||
                Window.GetWindow(_owner) is not { } window) return;
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "嵌入可编辑的 TrueType 字体",
                Filter = "TrueType 字体|*.ttf"
            };
            using var request = _import.Begin();
            if (request is null) return;
            try
            {
                if (picker.ShowDialog(window) != true || !request.IsCurrent) return;
                _reading = true;
                Status = "正在读取字体文件…";
                Requery();
                var bytes = await ReadFaceAsync(picker.FileName, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    _reading = false;
                    Requery();
                    if (!ReferenceEquals(_owner.Session, session) || session.Snapshot != snapshot)
                    {
                        Status = "文档已更新，请重新选择要嵌入的字体。";
                        return;
                    }
                    var original = ((TextDocument)snapshot.Document).FontTable;
                    Apply(document => WordSdk.PrepareFontEmbedding(document, bytes), "字体已嵌入");
                    var added = _table?.Families.FirstOrDefault(font => original?.Families.Contains(font) != true);
                    if (added is not null) Select(added.Family);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    _reading = false;
                    Status = error.Message;
                    Requery();
                }).ConfigureAwait(false);
            }
        }

        private static async Task<byte[]> ReadFaceAsync(string path, CancellationToken token)
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is <= 0 or > TextFontTable.MaximumFaceBytes)
                throw new InvalidDataException("字体文件须在 24 MiB 以内。");
            byte[] bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            return bytes;
        }

        private async Task CompareAsync()
        {
            if (_snapshot is not { } snapshot) return;
            using var request = _comparison.Begin();
            if (request is null) return;
            SetComparing(true);
            try
            {
                var result = await WordSdk.CompareFontLayoutsAsync(snapshot, request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    SetResult(result);
                    SetComparing(false);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    Status = error.Message;
                    SetComparing(false);
                }).ConfigureAwait(false);
            }
        }

        private void SetComparing(bool active)
        {
            _comparing = active;
            Notify(nameof(CompareLabel));
            Inspect.Requery();
        }

        private void SetResult(WordFontComparison? result)
        {
            _result = result;
            _diagnostics = result is null ? "" : string.Join("\n", result.DocumentFonts.Fonts
                .Where(font => font.HasDiagnostic || font.Source == FixedPageFontSource.EmbeddedDocument)
                .GroupBy(font => (font.RequestedFamily, font.ResolvedFamily, font.Source))
                .Select(group => DescribeFont(group.First(), group.Aggregate(FixedPageFontIssue.None, (issues, font) => issues | font.Issues),
                    group.SelectMany(font => font.MissingCodePoints).Distinct().Order())));
            Notify(nameof(Diagnostics));
            Notify(nameof(DiagnosticsVisibility));
            Notify(nameof(DiagnosticSummary));
            Notify(nameof(ResultVisibility));
            Notify(nameof(SystemPages));
            Notify(nameof(DocumentPages));
            Notify(nameof(Changes));
        }

        private static string DescribeFont(FixedPageFontUse use, FixedPageFontIssue issues, IEnumerable<int> missing)
        {
            List<string> details = [];
            if (use.Source == FixedPageFontSource.EmbeddedDocument) details.Add("文档嵌入");
            if (issues.HasFlag(FixedPageFontIssue.RequestedFamilyMissing)) details.Add("字体缺失");
            if (issues.HasFlag(FixedPageFontIssue.ConfiguredSubstitution)) details.Add("按规则替换");
            if (issues.HasFlag(FixedPageFontIssue.StyleSubstituted)) details.Add("字形样式替换");
            if (issues.HasFlag(FixedPageFontIssue.GlyphFallback)) details.Add("部分字符使用替换字体");
            if (issues.HasFlag(FixedPageFontIssue.MissingGlyph))
                details.Add("缺字 " + string.Join(" ", missing.Select(codePoint => $"U+{codePoint:X4}")));
            string name = use.RequestedFamily is { } requested && !requested.Equals(use.ResolvedFamily, StringComparison.OrdinalIgnoreCase)
                ? $"{requested} → {use.ResolvedFamily}" : use.ResolvedFamily;
            return name + "  ·  " + string.Join(" · ", details);
        }
    }
}
