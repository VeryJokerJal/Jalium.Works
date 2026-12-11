using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Documents;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Styling;
using Jalium.UI.Threading;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private static readonly DependencyProperty TabGroupProperty = DependencyProperty.RegisterAttached(
        "TabGroup", typeof(bool), typeof(WordEditor), new PropertyMetadata(false));

    private static Inline PresentTabRun(TextRun model, TextFormat? effective = null)
    {
        // Each field can have its own tab-size. Keep the literal tabs and restore
        // the original run boundary when reading the projection back into the model.
        var text = model.Text;
        int first = text.IndexOf('\t');
        if (first < 0 || text.IndexOf('\t', first + 1) < 0) return PresentRun(model, effective);
        var group = new Span();
        group.SetValue(TabGroupProperty, true);
        int start = 0;
        for (int tab = text.IndexOf('\t', first + 1); tab >= 0; tab = text.IndexOf('\t', tab + 1))
        {
            group.Inlines.Add(PresentRun(model with { Text = text[start..tab] }, effective));
            start = tab;
        }
        group.Inlines.Add(PresentRun(model with { Text = text[start..] }, effective));
        return group;
    }
}

public sealed partial class WordTextCanvas
{
    private sealed class ParagraphTabs(ImmutableArray<TextTabStop> stops, double interval, double firstIndent, string radix)
    {
        internal readonly ImmutableArray<TextTabStop> Stops = stops;
        internal readonly double Interval = interval;
        internal readonly double FirstIndent = firstIndent;
        internal readonly string Radix = radix;
        internal readonly Dictionary<Run, double> Sizes = [];
        internal readonly List<(int Offset, Run Run, TextTabLeader Leader)> Leaders = [];
    }

    private readonly Dictionary<Paragraph, ParagraphTabs> _tabParagraphs = [];
    private bool _tabLayoutQueued;
    internal bool UpdatingTabSpacing { get; private set; }

    internal void ClearParagraphTabs() => _tabParagraphs.Clear();

    internal void RegisterParagraphTabs(Paragraph paragraph, TextParagraphLayout layout, TextParagraph model, TextDocument document)
    {
        if (layout.Tabs.IsEmpty && layout.LeftIndent is null or 0) return;
        _tabParagraphs[paragraph] = new(layout.Tabs, document.DefaultTabWidth ?? TextParagraphLayout.StandardTabWidth,
            (layout.LeftIndent ?? 0) + (layout.FirstLineIndent ?? 0),
            TextTabStop.DecimalSymbol(model.Proofing?.Language ?? document.Proofing?.DefaultLanguage));
        RequestTabLayout();
    }

    internal bool NeedsTabProjection(Paragraph paragraph) => _tabParagraphs.ContainsKey(paragraph) &&
        WordEditor.LeafInlines(paragraph.Inlines).OfType<Run>().Any(run =>
            run.Text.IndexOf('\t') is >= 0 and var first && run.Text.IndexOf('\t', first + 1) >= 0);

    private void RequestTabLayout()
    {
        if (!IsLoaded || _tabLayoutQueued || UpdatingTabSpacing || _tabParagraphs.Count == 0) return;
        _tabLayoutQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _tabLayoutQueued = false;
            if (!IsLoaded || _tabParagraphs.Count == 0) return;
            UpdateLayout();
            var changes = new List<(Run Run, double Step)>();
            foreach (var (paragraph, tabs) in _tabParagraphs)
            {
                if (!paragraph.ContentStart.IsInSameDocument(Document.ContentStart))
                {
                    _tabParagraphs.Remove(paragraph);
                    continue;
                }
                MeasureTabs(paragraph, tabs, changes);
            }
            UpdatingTabSpacing = true;
            try
            {
                foreach (var (run, step) in changes)
                    Css.SetStyle(run, step > 0 ? FormattableString.Invariant($"tab-size: {step:0.########}px") : "tab-size: inherit");
                if (changes.Count != 0)
                {
                    _needsDocumentMeasure = true;
                    InvalidateMeasure();
                }
                InvalidateVisual();
            }
            finally { UpdatingTabSpacing = false; }
        });
    }

    private static Rect TabCharacter(Paragraph paragraph, int offset, LogicalDirection direction = LogicalDirection.Forward) =>
        paragraph.ContentStart.GetPositionAtOffset(offset)?.GetCharacterRect(direction) ?? Rect.Empty;

    private static bool SameTabLine(Rect first, Rect second) =>
        !first.IsEmpty && !second.IsEmpty && first.Bottom > second.Top && second.Bottom > first.Top;

    private static double TabStep(Run run, double advance, double targetFromEdge)
    {
        if (advance <= .05 || targetFromEdge <= .05) return .05;
        if (advance >= run.FontSize || advance > targetFromEdge) return targetFromEdge;
        // CSS skips one stop if the gap is less than half the width of a zero.
        // Choose a subdivision which makes that second stop the Word position.
        var zero = new FormattedText("0", run.FontFamily.Source, run.FontSize)
        {
            FontWeight = run.FontWeight.ToOpenTypeWeight(),
            FontStyle = run.FontStyle.ToOpenTypeStyle(),
            FontStretch = run.FontStretch.ToOpenTypeStretch()
        };
        return TextMeasurement.MeasureText(zero) && advance < zero.WidthIncludingTrailingWhitespace / 2
            ? targetFromEdge / (Math.Floor(targetFromEdge / advance + 1e-6) + 1)
            : targetFromEdge;
    }

    private static void MeasureTabs(Paragraph paragraph, ParagraphTabs tabs, List<(Run Run, double Step)> changes)
    {
        tabs.Leaders.Clear();
        if (tabs.Sizes.Count == 0 && !WordEditor.LeafInlines(paragraph.Inlines).OfType<Run>().Any(run => run.Text.Contains('\t')))
            return;
        var start = paragraph.ContentStart;
        var first = start.GetCharacterRect(LogicalDirection.Forward);
        if (first.IsEmpty) return;
        double origin = first.Left - tabs.FirstIndent * DipsPerPoint;
        string text = new TextRange(start, paragraph.ContentEnd).Text;
        var current = new Dictionary<Run, double>();
        double shift = 0;
        Rect previous = Rect.Empty;
        foreach (var run in WordEditor.LeafInlines(paragraph.Inlines).OfType<Run>())
        {
            int index = run.Text.IndexOf('\t');
            if (index < 0) continue;
            int offset = start.GetOffsetToPosition(run.ContentStart) + index;
            if ((uint)offset >= (uint)text.Length || text[offset] != '\t') continue;
            var box = TabCharacter(paragraph, offset);
            if (box.IsEmpty) continue;
            if (!SameTabLine(box, previous)) shift = 0;
            double cursor = box.Left + shift - origin;
            var stop = TextTabStop.Next(tabs.Stops, cursor / DipsPerPoint, tabs.Interval);
            double field = 0;
            double? radix = null;
            if (stop.Alignment is TextTabAlignment.Center or TextTabAlignment.Right or TextTabAlignment.Decimal)
            {
                int end = text.AsSpan(offset + 1).IndexOfAny('\t', '\r', '\n');
                end = end < 0 ? text.Length : offset + 1 + end;
                if (end > offset + 1)
                {
                    var from = TabCharacter(paragraph, offset + 1);
                    var to = TabCharacter(paragraph, end, LogicalDirection.Backward);
                    if (SameTabLine(from, to)) field = Math.Max(0, to.Right - from.Left);
                    int point = text.IndexOf(tabs.Radix, offset + 1, end - offset - 1, StringComparison.Ordinal);
                    if (point >= 0 && TabCharacter(paragraph, point) is { } at && SameTabLine(from, at))
                        radix = Math.Max(0, at.Left - from.Left);
                }
            }
            // Jalium aligns a preserved tab to a multiple of the run's tab-size
            // from the paragraph content edge. Word stops are relative to the column.
            double target = stop.Position * DipsPerPoint - stop.FieldOffset(field, radix);
            current[run] = TabStep(run, target - cursor, target - paragraph.Margin.Left);
            if (stop.Leader != TextTabLeader.None) tabs.Leaders.Add((offset, run, stop.Leader));
            shift = Math.Max(cursor, target) + origin - box.Right;
            previous = box;
        }
        foreach (var run in tabs.Sizes.Keys)
            if (!current.ContainsKey(run)) changes.Add((run, 0));
        foreach (var (run, step) in current)
            if (!tabs.Sizes.TryGetValue(run, out var old) || Math.Abs(old - step) > .000001)
                changes.Add((run, step));
        tabs.Sizes.Clear();
        foreach (var (run, step) in current) tabs.Sizes.Add(run, step);
    }

    private void DrawParagraphTabs(DrawingContext drawing)
    {
        var viewport = VisibleViewport();
        if (viewport.IsEmpty || viewport.Width <= 0 || viewport.Height <= 0) return;
        drawing.PushClip(new RectangleGeometry(viewport));
        foreach (var (paragraph, tabs) in _tabParagraphs)
        {
            if (!paragraph.ContentStart.IsInSameDocument(Document.ContentStart)) continue;
            foreach (var (offset, run, leader) in tabs.Leaders)
            {
                var box = TabCharacter(paragraph, offset);
                if (box.IsEmpty || !box.IntersectsWith(viewport)) continue;
                var brush = run.Foreground ?? paragraph.Foreground ?? Foreground;
                foreach (var mark in DocumentOutput.TabLeaderMarks(leader, (float)(run.FontSize / DipsPerPoint),
                    (float)(box.Left / DipsPerPoint), (float)(box.Width / DipsPerPoint),
                    (float)((box.Bottom - box.Height * .2) / DipsPerPoint)))
                    drawing.DrawRectangle(brush, null, new Rect(mark.Left * DipsPerPoint, mark.Top * DipsPerPoint,
                        mark.Width * DipsPerPoint, mark.Height * DipsPerPoint));
            }
            foreach (var stop in tabs.Stops)
            {
                if (stop.Alignment != TextTabAlignment.Bar) continue;
                var first = paragraph.ContentStart.GetCharacterRect(LogicalDirection.Forward);
                var last = paragraph.ContentEnd.GetCharacterRect(LogicalDirection.Backward);
                if (first.IsEmpty || last.IsEmpty || last.Bottom <= first.Top) continue;
                double x = first.Left + (stop.Position - tabs.FirstIndent) * DipsPerPoint;
                drawing.DrawRectangle(paragraph.Foreground ?? Foreground, null, new Rect(x, first.Top, 1, last.Bottom - first.Top));
            }
        }
        drawing.Pop();
    }
}
