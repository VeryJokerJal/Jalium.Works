using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct WordTextCluster(int Start, int End, float Left, float Right, bool RightToLeft);
internal readonly record struct WordTextLineGeometry(Guid ParagraphId, float Top, float Bottom,
    ImmutableArray<WordTextCluster> Clusters, bool RightToLeft = false);
internal sealed record WordTextPageGeometry(double Width, double Height, ImmutableArray<WordTextLineGeometry> Lines)
{
    internal Guid? InkAnchor { get; init; }
    internal ImmutableArray<WordFigurePlacement> Ink { get; init; } = [];
}

public static partial class DocumentOutput
{
    internal static Task<WordTextPageGeometry> GetWordTextPageAsync(DocumentSnapshot snapshot, int pageNumber,
        CancellationToken cancellationToken)
    {
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("仅文字文档支持页面文字选区。", nameof(snapshot));
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        return Task.Run(() =>
        {
            using var renderer = new PageRenderer(snapshot, cancellationToken);
            return renderer.LocateWordTextPage(document, pageNumber);
        }, cancellationToken);
    }

    private sealed partial class PageRenderer
    {
        internal WordTextPageGeometry LocateWordTextPage(TextDocument document, int pageNumber)
        {
            var page = new WordTextPageLocator(pageNumber);
            var sections = document.GetSectionLayouts();
            LayoutText(null, document, sections, CountPagesForRunningText(document, sections), textPage: page);
            return page.Complete();
        }

        private sealed class WordTextPageLocator(int pageNumber)
        {
            private readonly ImmutableArray<WordTextLineGeometry>.Builder _lines = ImmutableArray.CreateBuilder<WordTextLineGeometry>();
            private double _width, _height;

            internal int PageNumber { get; } = pageNumber;
            internal Guid? InkAnchor { get; set; }
            internal List<WordFigurePlacement> Ink { get; } = [];

            internal void Begin(PageSetup setup)
            {
                _width = setup.Width;
                _height = setup.Height;
            }

            internal WordTextPageGeometry Complete() => _width > 0 && _height > 0
                ? new(_width, _height, _lines.ToImmutable()) { InkAnchor = InkAnchor, Ink = [.. Ink] }
                : throw new ArgumentOutOfRangeException(nameof(PageNumber), "页面在当前版式中不存在。");

            internal void AddLine(ParagraphLine line, float x, float y, float width, float ascent, FixedPageRect clip,
                Func<int, bool, int>? sourceOffset = null)
            {
                if (line.ClipLineBox)
                    clip = clip with { Top = Math.Max(clip.Top, y + line.Before), Bottom = Math.Min(clip.Bottom, y + line.Before + line.LineHeight) };
                var placed = line.PlaceBody(x, y, width, ascent);
                var (left, _, expansion) = LineOrigin(line.Body, placed.Left, placed.Top, placed.Width, line.Alignment);
                float top = Math.Max(placed.Top, clip.Top);
                float bottom = Math.Min(placed.Top + line.Body.Height, clip.Bottom);
                if (bottom <= top || clip.Width <= 0) return;

                var clusters = ImmutableArray.CreateBuilder<WordTextCluster>();
                var complex = line.Body.Complex;
                for (int visual = 0; visual < line.Body.Spans.Count; visual++)
                {
                    int index = complex?.VisualOrder[visual] ?? visual;
                    var span = line.Body.Spans[index];
                    float right = left + span.Width;
                    float next = left + span.Advance(expansion);
                    if (span.SourceStart >= 0 && span.SourceEnd > span.SourceStart && span.NoteId is null)
                    {
                        if (complex is not null || span.Font is null || span.SourceEnd - span.SourceStart != span.Text.Length)
                            Add(span.SourceStart, span.SourceEnd, left, Math.Max(right, next), complex?.RightToLeft?[index] == true);
                        else
                        {
                            var elements = StringInfo.GetTextElementEnumerator(span.Text);
                            float start = left;
                            while (elements.MoveNext())
                            {
                                string element = elements.GetTextElement();
                                int offset = elements.ElementIndex + span.SourceStart;
                                int end = offset + element.Length;
                                float finish = end == span.SourceEnd ? right : Math.Min(right, start + span.Font.MeasureText(element));
                                Add(offset, end, start, end == span.SourceEnd ? Math.Max(finish, next) : finish, false);
                                start = finish;
                            }
                        }
                    }
                    left = next;
                }

                if (clusters.Count == 0 && line.Body.Spans.Count == 0 && left >= clip.Left && left <= clip.Right)
                    clusters.Add(new(line.Body.SourceEnd, line.Body.SourceEnd, left, left, false));
                if (clusters.Count > 0)
                    _lines.Add(new(line.ParagraphId, top, bottom, clusters.ToImmutable(), complex?.ParagraphRightToLeft ?? line.RightToLeft));

                void Add(int start, int end, float from, float to, bool rightToLeft)
                {
                    if (from > clip.Right || to < clip.Left) return;
                    int absoluteStart = sourceOffset?.Invoke(start, true) ?? start;
                    int absoluteEnd = sourceOffset?.Invoke(end, false) ?? end;
                    if (absoluteStart >= 0 && absoluteEnd > absoluteStart)
                        clusters.Add(new(absoluteStart, absoluteEnd, Math.Max(from, clip.Left), Math.Min(to, clip.Right), rightToLeft));
                }
            }
        }
    }
}
