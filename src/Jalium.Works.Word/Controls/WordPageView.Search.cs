using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed partial class WordPageView
{
    private SearchPageRange? _searchRange;
    private bool _scrollSearchRange;

    internal bool ShowsHiddenText => _showHiddenText;

    internal bool TryShowSearchRange(DocumentSnapshot snapshot, WordTextRange range)
    {
        if (!ReferenceEquals(_snapshot, snapshot) || _textLayout is not { } layout || layout.PageNumber != _page + 1 ||
            layout.GetCaret(range.Start) is null || SearchBounds(layout, range).IsEmpty) return false;
        ShowSearchRange(snapshot, range, layout.PageNumber);
        return true;
    }

    internal void ShowSearchRange(DocumentSnapshot snapshot, WordTextRange range, int page, bool includePoint = false)
    {
        if (!ReferenceEquals(_snapshot, snapshot)) return;
        _searchRange = new(snapshot, range, page, includePoint);
        _scrollSearchRange = true;
        NavigateOutlinePage(page);
        UpdateSearchGeometry();
    }

    internal void ClearLocatedComment()
    {
        if (_searchRange is { IncludePoint: true }) ClearSearchRange();
    }

    internal void ClearSearchRange()
    {
        _searchRange = null;
        _scrollSearchRange = false;
        _tools.SearchGeometry = null;
    }

    private void UpdateSearchGeometry()
    {
        if (_searchRange is not { } hit || !ReferenceEquals(hit.Snapshot, _snapshot) ||
            _tools.PageImage is null || _textLayout is not { } layout || layout.PageNumber != _page + 1)
        {
            _tools.SearchGeometry = null;
            return;
        }
        var boxes = SearchBounds(layout, hit.Range, hit.IncludePoint);
        if (boxes.IsEmpty)
        {
            _tools.SearchGeometry = null;
            return;
        }

        double scaleX = _tools.PageWidth / layout.Bounds.Width, scaleY = _tools.PageHeight / layout.Bounds.Height;
        var geometry = new GeometryGroup();
        foreach (var box in boxes)
            geometry.Children.Add(new RectangleGeometry(new Rect(box.X * scaleX, box.Y * scaleY, box.Width * scaleX, box.Height * scaleY)));
        _tools.SearchGeometry = geometry;
        if (_scrollSearchRange && hit.Page == layout.PageNumber)
        {
            _scrollSearchRange = false;
            var first = boxes[0];
            var position = new Point(first.X * scaleX, first.Y * scaleY);
            _ = Dispatcher.BeginInvoke(() => ScrollToSearchRange(hit, position, first.Height * scaleY));
        }
    }

    private static ImmutableArray<LayoutRect> SearchBounds(WordPageTextLayout layout, WordTextRange range, bool includePoint = false)
    {
        var boxes = layout.GetSelectionBounds(range.Start, range.End);
        if (!boxes.IsEmpty || !includePoint && range.Start.ParagraphId == range.End.ParagraphId ||
            layout.GetCaret(range.Start) is not { } marker)
            return boxes;
        return [marker.Bounds with { Width = 3 }];
    }

    private void ScrollToSearchRange(SearchPageRange hit, Point position, double height)
    {
        if (!ReferenceEquals(hit, _searchRange) || hit.Page != _page + 1 || _pageImage is not { } image ||
            _scroll is not { ViewportHeight: > 0 } scroll) return;
        scroll.UpdateLayout();
        var point = image.TranslatePoint(position, scroll);
        if (point.Y < 12 || point.Y + height > scroll.ViewportHeight - 12)
            scroll.ScrollToVerticalOffset(Math.Max(0, scroll.VerticalOffset + point.Y - scroll.ViewportHeight * .25));
        if (point.X < 12 || point.X > scroll.ViewportWidth - 32)
            scroll.ScrollToHorizontalOffset(Math.Max(0, scroll.HorizontalOffset + point.X - scroll.ViewportWidth * .15));
    }

    private sealed record SearchPageRange(DocumentSnapshot Snapshot, WordTextRange Range, int Page, bool IncludePoint);
}
