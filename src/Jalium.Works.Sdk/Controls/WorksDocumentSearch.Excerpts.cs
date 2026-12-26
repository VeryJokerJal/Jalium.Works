using Jalium.UI;
using Jalium.UI.Input;

namespace Jalium.Works.Sdk.UI;

public sealed partial class WorksDocumentSearch
{
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && !InputMethod.IsComposing && _state.Escape())
            e.Handled = true;
    }

    private void FocusExcerpts() => Dispatcher.BeginInvoke(() =>
    {
        if (GetTemplateChild("PART_ExcerptsBack") is WorkButton { IsVisible: true } button) button.Focus();
    });

    private sealed class Result : Bindable
    {
        internal readonly RemoteDocumentSearchHit Hit;
        private int _order;

        internal Result(SearchState state, RemoteDocumentSearchHit hit, string icon, string detail,
            string? number, string? summary, WorksCommand open)
        {
            Hit = hit;
            Icon = icon;
            Detail = detail;
            Number = number ?? "";
            Summary = summary ?? hit.Snippet;
            Open = open;
            Toggle = new(() => state.Toggle(this), () => state.CanToggle(this));
        }

        public string Name => Hit.Name;
        public string Icon { get; }
        public string Detail { get; }
        public string Number { get; }
        public string Summary { get; }
        public string Label => $"打开只读快照 {Name} {Detail} {Hit.Snippet}";
        public WorksCommand Open { get; }
        public WorksCommand Toggle { get; }
        public Visibility ToggleVisibility => UiState.Visible(Hit.Field is RemoteSearchField.Content or RemoteSearchField.Comment);
        public bool Included => _order > 0;
        public string ToggleCaption => Included ? $"已选 {_order}" : "摘录";
        public string ToggleLabel => (Included ? "移出摘录 " : "加入摘录 ") + $"{Name} {Hit.Snippet} {Detail}" +
            (Included ? $"，当前排在第 {_order} 条" : "");

        internal void SelectionChanged(int order)
        {
            if (_order != order)
            {
                _order = order;
                Notify(nameof(Included));
                Notify(nameof(ToggleCaption));
                Notify(nameof(ToggleLabel));
            }
            Toggle.Requery();
        }
    }

    private sealed partial class SearchState
    {
        private readonly List<Result> _selection = [];
        public WorksCommand Review { get; }
        public WorksCommand Back { get; }
        public WorksCommand ClearSelection { get; }
        public string ReviewLabel => $"查看摘录 · {_selection.Count}";
        public string ExcerptTitle => $"“{Text.Trim()}” 的原文摘录";
        public Visibility SelectionVisibility => UiState.Visible(_selection.Count > 0);
        public Visibility ExcerptVisibility => UiState.Visible(Excerpts.Length != 0);
        public Visibility ResultsVisibility => UiState.Visible(Excerpts.Length == 0);
        public Result[] Excerpts { get; private set; } = [];

        internal bool Escape()
        {
            if (_busy) Cancel.Execute(null);
            else if (Excerpts.Length > 0) Back.Execute(null);
            else if (_selection.Count > 0) Unselect();
            else return false;
            return true;
        }

        internal bool CanToggle(Result row) => !_busy && Results.Contains(row) &&
            row.Hit.Field is RemoteSearchField.Content or RemoteSearchField.Comment &&
            (_selection.Count < RemoteDocumentExcerpts.MaximumSources || row.Included);

        internal void Toggle(Result row)
        {
            if (!CanToggle(row)) return;
            if (!_selection.Remove(row)) _selection.Add(row);
            NotifySelection();
        }

        private void Unselect()
        {
            _selection.Clear();
            NotifySelection();
            _owner.FocusSearch();
        }

        private void NotifySelection()
        {
            foreach (var row in Results) row.SelectionChanged(_selection.IndexOf(row) + 1);
            Notify(nameof(ReviewLabel));
            Notify(nameof(SelectionVisibility));
            Review.Requery();
            ClearSelection.Requery();
        }

        private void BackToResults()
        {
            // A grant can be withdrawn while the excerpts are on screen. Check the query again.
            Invalidate("");
            Search.Execute(null);
            _owner.Dispatcher.BeginInvoke(_owner.FocusSearch);
        }

        private async Task ReviewAsync()
        {
            if (_busy || _selection.Count == 0 || _owner.Client is not { } client) return;
            var hits = _selection.Select(row => row.Hit).ToArray();
            if (!hits.All(Allowed)) { Invalidate("来源已变化，请重新搜索。"); return; }
            using var request = _requests.Begin();
            if (request is null) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(18));
            Publish(true, "正在核对所选来源的权限和修订…", []);
            try
            {
                var result = await client.ReadExcerptsAsync(Text, hits, timeout.Token);
                if (!request.IsCurrent) return;
                timeout.Token.ThrowIfCancellationRequested();
                if (!hits.All(Allowed)) throw new InvalidDataException();
                var rows = result.Items.Select((item, i) =>
                {
                    string text = (item.SourceStart > 0 ? "…" : "") + item.Text + (item.Continues ? "…" : "");
                    return Row(hits[i], _generation, (i + 1).ToString("D2"), text);
                }).ToArray();
                Publish(false, $"{rows.Length} 条原文 · 按选择顺序排列", [], excerpts: rows);
                _owner.FocusExcerpts();
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or
                OperationCanceledException or InvalidDataException or TimeoutException or ArgumentException)
            {
                if (!request.IsCurrent) return;
                Publish(false, "无法核对全部来源，请刷新文件空间后重新搜索。", []);
                _owner.FocusSearch();
            }
        }
    }
}
