using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    private int _findPage;
    private ImmutableArray<LogicalBounds> _findBounds = [];

    private void LocateFindMatch(int page, ImmutableArray<LogicalBounds> bounds)
    {
        ClearOcrSearchCue();
        _findPage = page;
        _findBounds = bounds;
        if (bounds.IsDefaultOrEmpty)
            Navigate(page - 1);
        else
        {
            var first = bounds[0];
            VisitDestination(this, new PdfPageDestination(page, Math.Max(0, first.X - .12), Math.Max(0, first.Y - .15)));
        }
        _tools.NotifySearchGeometry();
    }

    private void ClearFindCue()
    {
        _pendingTextHit = null;
        _findPage = 0;
        _findBounds = [];
        _tools.NotifySearchGeometry();
    }

    private void StepFindShortcut(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F3 || _tools.Hits.Count < 2 ||
            (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Control)) != 0)
            return;
        _tools.StepFind((Keyboard.Modifiers & ModifierKeys.Shift) == 0 ? 1 : -1);
        e.Handled = true;
    }

    private sealed record PageTextCue(Thickness Margin, double Width, double Height);

    private sealed partial class ReaderTools
    {
        private ReaderHit? _currentHit;
        public WorksCommand PreviousFindCommand { get; }
        public WorksCommand NextFindCommand { get; }
        public string CurrentFindPosition => _currentHit is null ? "" : $"{Hits.IndexOf(_currentHit) + 1} / {Hits.Count}";
        public Visibility FindNavigationVisibility => UiState.Visible(Hits.Count > 0);
        public ImmutableArray<PageTextCue> FindCues => _owner._bitmap is null || _owner._findPage != _owner.CurrentPageNumber || _owner._findBounds.IsDefaultOrEmpty
            ? [] : PageTextCues(_owner._findBounds);

        private ImmutableArray<PageTextCue> PageTextCues(ImmutableArray<LogicalBounds> bounds) => bounds.Select(box =>
            {
                double left = Math.Max(0, box.X * PageWidth - 1);
                double top = Math.Max(0, box.Y * PageHeight - 1);
                return new PageTextCue(new Thickness(left, top, 0, 0),
                    Math.Min(box.Width * PageWidth + 2, PageWidth - left),
                    Math.Min(box.Height * PageHeight + 2, PageHeight - top));
            }).ToImmutableArray();

        internal void NotifySearchGeometry() => Notify(nameof(FindCues));

        internal void ClearSearchResults()
        {
            if (_currentHit is { } previous) previous.IsCurrent = false;
            _currentHit = null;
            Hits.Clear();
            _owner.ClearFindCue();
            _owner.ClearOcrSearchCue();
            UpdateFindNavigation();
        }

        internal void SelectResult(ReaderHit hit)
        {
            if (!Hits.Contains(hit)) return;
            if (_currentHit is { } previous) previous.IsCurrent = false;
            _currentHit = hit;
            hit.IsCurrent = true;
            UpdateFindNavigation();
            hit.Navigate();
        }

        internal void StepFind(int direction)
        {
            if (Hits.Count == 0) return;
            int current = _currentHit is null ? -1 : Hits.IndexOf(_currentHit);
            SelectResult(Hits[(current + direction + Hits.Count) % Hits.Count]);
        }

        private void UpdateFindNavigation()
        {
            Notify(nameof(CurrentFindPosition));
            Notify(nameof(FindNavigationVisibility));
            PreviousFindCommand.Requery();
            NextFindCommand.Requery();
        }
    }
}
