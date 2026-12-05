using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private const int WordWrapPassLimit = 8;
        private const float WordWrapPositionTolerance = .02f;
        private TextDocument? _wordWrapDocument;
        private ImmutableArray<TextSectionLayout> _wordWrapSections;
        private WordBeforeAnchorPlan? _wordWrapPlan;

        private int LayoutText(IWordCompatibilityDrawing? drawing, TextDocument document, ImmutableArray<TextSectionLayout> layouts, int total,
            WordAnchorLocator? anchors = null, ICollection<WordFigurePlacement>? figureLocations = null, IWordPageOutput? nativeOutput = null,
            WordPdfNavigation? navigation = null, WordTextPageLocator? textPage = null)
        {
            if (!ReferenceEquals(document, _wordWrapDocument) || !_wordWrapSections.AsSpan().SequenceEqual(layouts.AsSpan()))
            {
                _wordWrapPlan = PrepareWordBeforeAnchorPlan(document, layouts);
                _wordWrapDocument = document;
                _wordWrapSections = layouts;
            }
            return LayoutTextCore(drawing, document, layouts, total, _wordWrapPlan, null, anchors, figureLocations, nativeOutput, navigation, textPage);
        }

        private WordBeforeAnchorPlan? PrepareWordBeforeAnchorPlan(TextDocument document, ImmutableArray<TextSectionLayout> sections)
        {
            if ((document.Paragraphs.Length < 2 && document.Tables.IsEmpty) || !MayWrapEarlierContent(document)) return null;

            // Measure without painting. Each pass uses the exact same body, note and table rules as the final layout.
            var placements = new Dictionary<WordWrapIdentity, WordEarlyPlacement>();
            var minimumSites = new Dictionary<Guid, WordBodySite>();
            WordBeforeAnchorPlan? plan = null;
            for (int pass = 0; pass < WordWrapPassLimit; pass++)
            {
                token.ThrowIfCancellationRequested();
                var survey = new WordWrapSurvey();
                LayoutTextCore(null, document, sections, 0, plan, survey);
                if (placements.Count == survey.Placements.Count && placements.All(item =>
                    survey.Placements.TryGetValue(item.Key, out var next) && item.Value.SameWrap(next))) return plan;

                foreach (var (identity, previous) in placements)
                {
                    if (!survey.Placements.TryGetValue(identity, out var next) || previous.SameWrap(next) ||
                        !survey.FirstSites.TryGetValue(identity.Paragraph, out var first) ||
                        first.Page != next.Site.Page || first.Column != next.Site.Column ||
                        !next.Site.IsAfter(previous.Site)) continue;
                    // Prevent return to a conflicting page or column. Discard the abandoned pass's vertical gap.
                    var minimum = next.Site.Page != previous.Site.Page ? new WordBodySite(previous.Site.Page + 1, 0, 0) :
                        next.Site.Column != previous.Site.Column ? new WordBodySite(previous.Site.Page, previous.Site.Column + 1, 0) : first;
                    if (!minimumSites.TryGetValue(identity.Paragraph, out var floor) || minimum.IsAfter(floor))
                        minimumSites[identity.Paragraph] = minimum;
                }
                placements = survey.Placements;
                plan = new(placements.Values.ToLookup(item => item.Site.Page), minimumSites, PlaceBelowBody: false);
            }

            // An inconsistent set of floating constraints must not leave stale exclusions or overlap committed text.
            return new(Array.Empty<WordEarlyPlacement>().ToLookup(item => item.Site.Page),
                new Dictionary<Guid, WordBodySite>(), PlaceBelowBody: true);
        }

        private static bool MayWrapEarlierContent(TextDocument document) =>
            document.Tables.Any(table => table.FloatingPosition is { } position &&
                (document.KeepFloatingTablesOnPage || position.Vertical != TextTablePositionReference.Text ||
                    position.Y < 0 || position.DistanceTop > 0)) ||
            document.Figures.Any(figure => MayReachAbove(figure.Anchor) && WrapsWordText(figure.Anchor)) ||
            document.Paragraphs.Any(paragraph => paragraph.Runs.Any(run =>
                (run.Picture ?? run.ContentControl?.Picture)?.Anchor is { } anchor && WrapsWordText(anchor) && MayReachAbove(anchor)));

        private static bool MayReachAbove(TextPictureAnchor anchor) =>
            anchor.Vertical is TextPictureVerticalReference.Page or TextPictureVerticalReference.Margin ||
            anchor.VerticalAlignment is TextPictureAlignment.Center or TextPictureAlignment.End ||
            anchor.Y < 0 || anchor.DistanceTop > 0 || anchor.UsesContour;

        private readonly record struct WordBodySite(int Page, int Column, float Top)
        {
            internal bool IsAfter(WordBodySite earlier) => Page > earlier.Page || Page == earlier.Page &&
                (Column > earlier.Column || Column == earlier.Column && Top > earlier.Top + WordWrapPositionTolerance);

            internal bool IsOn(int page, int column) => Page == page && Column == column;
        }

        private readonly record struct WordWrapIdentity(Guid Paragraph, Guid Object, bool Table);
        private readonly record struct WordWrapExclusion(TextPictureAnchor Anchor, WordObjectBounds Bounds,
            WordWrapGeometry? Shape, bool Table)
        {
            internal WordObjectBounds Visible => Shape?.Bounds ?? Bounds;
        }

        private sealed record WordEarlyPlacement(WordWrapIdentity Identity, WordBodySite Site, WordWrapExclusion Exclusion)
        {
            internal bool SameWrap(WordEarlyPlacement other) =>
                Site.Page == other.Site.Page && Exclusion.Anchor == other.Exclusion.Anchor &&
                Near(Exclusion.Visible, other.Exclusion.Visible) && Near(Exclusion.Bounds, other.Exclusion.Bounds);

            private static bool Near(WordObjectBounds first, WordObjectBounds second) =>
                Math.Abs(first.Left - second.Left) <= WordWrapPositionTolerance && Math.Abs(first.Top - second.Top) <= WordWrapPositionTolerance &&
                Math.Abs(first.Right - second.Right) <= WordWrapPositionTolerance && Math.Abs(first.Bottom - second.Bottom) <= WordWrapPositionTolerance;
        }

        private sealed record WordBeforeAnchorPlan(ILookup<int, WordEarlyPlacement> Pages,
            IReadOnlyDictionary<Guid, WordBodySite> MinimumSites, bool PlaceBelowBody);

        private sealed class WordWrapSurvey
        {
            internal Dictionary<WordWrapIdentity, WordEarlyPlacement> Placements { get; } = [];
            internal Dictionary<Guid, WordBodySite> FirstSites { get; } = [];

            internal void Observe(Guid? paragraphId, WordBodySite site, float pageTop, float earlierEnd,
                IEnumerable<WordFloatingObject> objects)
            {
                if (paragraphId is { } paragraph) FirstSites.TryAdd(paragraph, site);
                if (earlierEnd <= pageTop + WordWrapPositionTolerance) return;
                foreach (var item in objects)
                {
                    if (item.Owner is not { } owner || !WrapsWordText(item.Anchor)) continue;
                    var exclusion = item.Exclusion;
                    if (exclusion.Visible.Top - item.Anchor.DistanceTop >= earlierEnd - WordWrapPositionTolerance) continue;
                    var id = item.Table?.Table ?? item.Picture?.Model.Id ?? item.Figure?.Figure.Root.Id;
                    if (id is null) continue;
                    var identity = new WordWrapIdentity(owner, id.Value, item.Table is not null);
                    Placements[identity] = new(identity, site, exclusion);
                }
            }
        }
    }
}
