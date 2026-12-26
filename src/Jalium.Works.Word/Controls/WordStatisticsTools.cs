using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

[TemplatePart(Name = "PART_StatisticsPane", Type = typeof(FrameworkElement))]
public partial class WordEditor
{
    private FrameworkElement? _statisticsPane;

    internal bool CanShowStatistics => _statisticsPane is not null && Session?.Snapshot.Document is TextDocument && !_showingMergePreview;

    internal void ToggleStatistics() => _tools.Statistics.Toggle();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || _tools.Speech.HandleKey(e)) return;
        if (_tools.Fonts.IsOpen)
        {
            if (e.Key == Key.Escape && !HasInputComposition)
            {
                _tools.Fonts.Dismiss.Execute(null);
                e.Handled = true;
            }
            return;
        }
        if (!HasInputComposition && e.KeyboardModifiers == ModifierKeys.Control && e.Key is Key.F or Key.H)
        {
            OpenSearch(replace: e.Key == Key.H);
            e.Handled = true;
            return;
        }
        if (!CanShowStatistics) return;
        if (e.Key == Key.G && e.KeyboardModifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            ToggleStatistics();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _tools.Statistics.IsOpen && !HasInputComposition)
        {
            _tools.Statistics.Close();
            e.Handled = true;
        }
    }

    internal void StatisticsSelectionChanged()
    {
        if (_tools.Statistics.IsOpen && CanShowStatistics && Session?.Snapshot is { Document: TextDocument } snapshot)
            _tools.Statistics.Observe(snapshot, CaptureStatisticsSelection(snapshot));
    }

    private WordPageTextSelection? CaptureStatisticsSelection(DocumentSnapshot snapshot)
    {
        if (IsPageViewOpen) return _pageView?.CurrentTextSelection(snapshot);
        return CaptureSearchSelection((TextDocument)snapshot.Document) is { Start: var start, End: var end }
            ? new(snapshot, [new(start, end)])
            : null;
    }

    private sealed class StatisticsTools : Bindable, IDisposable
    {
        private readonly WordEditor _owner;
        private readonly LatestUiRequest _calculation = new(), _summary = new();
        private readonly StatisticsMetric _words = new("词数"), _han = new("汉字"),
            _characters = new("字符"), _nonWhitespace = new("字符（不含空白）"),
            _paragraphs = new("段落"), _pages = new("物理页");
        private DocumentSnapshot? _snapshot;
        private WordPageTextSelection? _selection;
        private WordStatisticsOptions _options = new();
        private bool _open, _useSelection;
        private string _message = "";

        internal StatisticsTools(WordEditor owner)
        {
            _owner = owner;
            Metrics = [_words, _han, _characters, _nonWhitespace, _paragraphs, _pages];
            ToggleCommand = new(Toggle, () => owner.CanShowStatistics);
            ShowDocument = new(() => SetScope(false));
            ShowSelection = new(() => SetScope(true), () => _selection is { IsEmpty: false });
            Dismiss = new(() => Close());
        }

        public WorksCommand ToggleCommand { get; }
        public WorksCommand ShowDocument { get; }
        public WorksCommand ShowSelection { get; }
        public WorksCommand Dismiss { get; }
        public IReadOnlyList<StatisticsMetric> Metrics { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(_open);
        public bool SelectionCurrent => _useSelection;
        public bool DocumentCurrent => !_useSelection;
        public string Message
        {
            get => _message;
            private set { if (Set(ref _message, value)) Notify(nameof(MessageVisibility)); }
        }
        public Visibility MessageVisibility => UiState.Visible(_message.Length != 0);

        public bool IncludeFootnotes
        {
            get => _options.IncludeFootnotes;
            set => UpdateOptions(_options with { IncludeFootnotes = value }, nameof(IncludeFootnotes));
        }
        public bool IncludeEndnotes
        {
            get => _options.IncludeEndnotes;
            set => UpdateOptions(_options with { IncludeEndnotes = value }, nameof(IncludeEndnotes));
        }
        public bool IncludeHiddenText
        {
            get => _options.IncludeHiddenText;
            set => UpdateOptions(_options with { IncludeHiddenText = value }, nameof(IncludeHiddenText));
        }
        public bool CountHanAsWords
        {
            get => _options.CountHanAsWords;
            set => UpdateOptions(_options with { CountHanAsWords = value }, nameof(CountHanAsWords));
        }

        internal void Toggle()
        {
            if (_open)
            {
                Close();
                return;
            }
            if (!_owner.CanShowStatistics || _owner.Session?.Snapshot is not { Document: TextDocument } before) return;
            var cellSelection = _owner._inlineCellDraft is null ? null : _owner.CaptureStatisticsSelection(before);
            if (!_owner.TryCommitPendingInput() || _owner.Session?.Snapshot is not { Document: TextDocument } snapshot) return;
            _snapshot = snapshot;
            _selection = cellSelection is not null ? new(snapshot, cellSelection.Ranges) : _owner.CaptureStatisticsSelection(snapshot);
            _useSelection = _selection is { IsEmpty: false };
            _open = true;
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            NotifyScope();
            ShowSelection.Requery();
            Recalculate();
            _owner._statisticsPane?.Focus();
        }

        internal void Close(bool restoreFocus = true)
        {
            _calculation.Cancel();
            if (!_open) return;
            _snapshot = null;
            _selection = null;
            _open = false;
            Notify(nameof(IsOpen));
            Notify(nameof(Visibility));
            ShowSelection.Requery();
            if (restoreFocus) _owner.Activate();
        }

        internal void Observe(DocumentSnapshot snapshot, WordPageTextSelection? selection)
        {
            if (!_open) return;
            bool snapshotChanged = !ReferenceEquals(_snapshot, snapshot);
            bool selectionChanged = !(_selection?.Ranges ?? []).SequenceEqual(selection?.Ranges ?? []);
            if (!snapshotChanged && !selectionChanged) return;
            _snapshot = snapshot;
            _selection = selection;
            ShowSelection.Requery();
            bool refresh = snapshotChanged || _useSelection;
            if (_useSelection && selection is not { IsEmpty: false })
            {
                _useSelection = false;
                NotifyScope();
            }
            if (refresh) Recalculate();
        }

        internal void Reset()
        {
            _summary.Cancel();
            Close(restoreFocus: false);
        }

        internal void RefreshSummary(DocumentSnapshot snapshot, TextDocument document, string details)
        {
            if (_summary.Begin() is not { } request) return;
            string baseline = $"{document.Paragraphs.Length:N0} 段正文{details}";
            _owner.SetStatus(baseline);
            _ = CompleteSummaryAsync(request, snapshot, document, details, baseline);
        }

        private async Task CompleteSummaryAsync(LatestUiRequest.Request request, DocumentSnapshot snapshot, TextDocument document,
            string details, string baseline)
        {
            using (request)
            {
                try
                {
                    await Task.Delay(160, request.Token).ConfigureAwait(false);
                    var text = await Task.Run(() => WordStatisticsCalculator.CountMainText(document, request.Token), request.Token)
                        .ConfigureAwait(false);
                    await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                    {
                        if (ReferenceEquals(_owner.Session?.Snapshot, snapshot) && _owner.ViewStatus == baseline)
                            _owner.SetStatus($"{text.Words:N0} 词  ·  {text.Characters:N0} 字符  ·  {text.Paragraphs:N0} 段{details}");
                    }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    System.Diagnostics.Trace.WriteLine($"Word text totals could not be computed. {error}");
                }
            }
        }

        private void SetScope(bool selection)
        {
            if (!_open || _useSelection == selection) return;
            _useSelection = selection;
            NotifyScope();
            Recalculate();
        }

        private void NotifyScope()
        {
            Notify(nameof(SelectionCurrent));
            Notify(nameof(DocumentCurrent));
        }

        private void UpdateOptions(WordStatisticsOptions options, string property)
        {
            if (_options == options) return;
            _options = options;
            Notify(property);
            Recalculate();
        }

        private void Recalculate()
        {
            if (!_open || _snapshot is not { } snapshot || _calculation.Begin() is not { } request) return;
            foreach (var metric in Metrics) metric.Present(null);
            Message = "正在统计…";
            _ = CompleteAsync(request, snapshot, _options, _useSelection ? _selection : null);
        }

        private async Task CompleteAsync(LatestUiRequest.Request request, DocumentSnapshot snapshot, WordStatisticsOptions options,
            WordPageTextSelection? selection)
        {
            using (request)
            {
                try
                {
                    await Task.Delay(100, request.Token).ConfigureAwait(false);
                    var result = await WordSdk.CalculateStatisticsAsync(snapshot, options, selection, request.Token).ConfigureAwait(false);
                    await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                    {
                        _words.Present(result.Words);
                        _han.Present(result.HanCharacters);
                        _characters.Present(result.Characters);
                        _nonWhitespace.Present(result.CharactersWithoutWhitespace);
                        _paragraphs.Present(result.Paragraphs);
                        _pages.Present(result.Pages);
                        Message = "";
                    }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    await UiState.PublishAsync(_owner.Dispatcher, request, () => Message = $"无法统计当前内容。{error.Message}")
                        .ConfigureAwait(false);
                }
            }
        }

        public void Dispose()
        {
            _calculation.Dispose();
            _summary.Dispose();
        }
    }

    private sealed class StatisticsMetric(string label) : Bindable
    {
        private string _value = "—";
        public string Label { get; } = label;
        public string Value => _value;
        public string AccessibleValue => $"{Label} {Value}";

        internal void Present(long? total)
        {
            if (!Set(ref _value, total?.ToString("N0") ?? "—", nameof(Value))) return;
            Notify(nameof(AccessibleValue));
        }
    }
}
