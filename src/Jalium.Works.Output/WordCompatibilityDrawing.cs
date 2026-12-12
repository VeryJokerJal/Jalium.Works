using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private interface IWordCompatibilityDrawing
        {
            int? LastPage { get; }
            bool IsDrawing { get; }
            void Begin(PageSetup setup, uint background, bool captureBody, TextPageDecorations? decorations,
                PageHeaderFooter? bands, int displayedNumber, bool firstInSection, ImmutableDictionary<Guid, RasterAsset> assets);
            void End(FloatingWordPage? floating);
            void BeginClip(float left, float top, float right, float bottom);
            void EndClip();
            void DrawParagraphLine(ParagraphLine line, float x, float y, float width, float? ascent = null,
                Func<int, bool, int>? sourceOffset = null);
            void DrawTextLine(TextLine line, float x, float y, float width, ParagraphAlignment alignment);
            void DrawColumnRule(float x, float top, float bottom);
            void BeginTableCell(WordTableCellPaint paint);
            void BeginTableHeaderRepeat();
            void EndTableHeaderRepeat();
            void DrawFootnotes(FootnotePages notes, WordAnchorLocator? anchors, float x, float bottom, float width, int page, int label);
            void DrawEndnote(WordAnchorLocator? anchors, NoteLine note, float x, float top, float width, int page, int label);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void LocateFootnotes(FootnotePages notes, WordAnchorLocator? anchors, float x, float bottom, float width, int page, int label)
            => notes.Draw(null, anchors, x, bottom, width, page, label);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LocateEndnote(WordAnchorLocator? anchors, NoteLine note, float x, float top, float width, int page, int label)
            => DrawNoteBody(null, anchors, note, x, top, width, page, label);

        private void DrawWordParagraphFragment(FixedPageCanvas canvas, ParagraphLine line, float x, float y, float width,
            float baselineOffset, PdfWordTagPlan? tags = null, Func<int, bool, int>? sourceOffset = null)
        {
            if (line.ClipLineBox)
            {
                canvas.Save();
                canvas.ClipRect(new(x + Math.Min(0, line.Indent), y + line.Before,
                    x + width - Math.Min(0, line.RightIndent), y + line.Before + line.LineHeight));
            }
            try
            {
                foreach (var bar in line.BarPositions)
                {
                    float position = line.FromStart(bar, width);
                    if (position >= Math.Min(0, line.Indent) && position <= width - Math.Min(0, line.RightIndent))
                        Fill(canvas, FixedPageRect.Create(x + position - .3f, y + line.Before, .6f, line.LineHeight), 0xff4d5f55);
                }
                if (line.Label is { } marker)
                    DrawFragment(marker, x + line.FromStart(line.MarkerX, width, marker.Width), y + baselineOffset - marker.Ascent, marker.Width, ParagraphAlignment.Left, label: true);
                var body = line.PlaceBody(x, y, width, baselineOffset);
                DrawFragment(line.Body, body.Left, body.Top, body.Width, line.Alignment, label: false);
            }
            finally
            {
                if (line.ClipLineBox) canvas.Restore();
            }

            void DrawFragment(TextLine fragment, float left, float top, float measure, ParagraphAlignment alignment, bool label)
            {
                if (tags is null || !fragment.Spans.Any(span => span.Picture is not null || !string.IsNullOrWhiteSpace(span.Text)))
                {
                    DrawLine(canvas, fragment, left, top, measure, alignment);
                    return;
                }
                if (!label && tags.HasInlineTags(line.ParagraphId))
                {
                    PdfTagNode? current = null;
                    try { DrawLine(canvas, fragment, left, top, measure, alignment, BeginSpan); }
                    finally { if (current is not null) canvas.EndTag(); }
                    return;

                    void BeginSpan(GlyphPiece span)
                    {
                        int offset = sourceOffset?.Invoke(span.SourceStart, true) ?? span.SourceStart;
                        var node = tags.ResolveInline(line.ParagraphId, offset);
                        if (ReferenceEquals(current, node)) return;
                        if (current is not null) canvas.EndTag();
                        current = null;
                        tags.Record(_pageCount, node);
                        canvas.BeginTag();
                        current = node;
                    }
                }
                tags.Record(_pageCount, line.ParagraphId, label);
                canvas.BeginTag();
                try { DrawLine(canvas, fragment, left, top, measure, alignment); }
                finally { canvas.EndTag(); }
            }
        }

        private static void BeginWordTableCell(FixedPageCanvas canvas, WordTableCellPaint paint)
        {
            var bounds = paint.Bounds;
            Fill(canvas, bounds, paint.Fill);
            if (paint.Borders is { } borders)
            {
                foreach (var mark in borders)
                {
                    if (mark.Clip is { } clip)
                    {
                        canvas.Save();
                        canvas.ClipRect(clip);
                    }
                    canvas.DrawPath(mark.Path, null, mark.Stroke);
                    if (mark.Clip is not null) canvas.Restore();
                }
            }
            else if (paint.TopEdge && paint.BottomEdge) Stroke(canvas, bounds, WordTableBorder, WordTableBorderWidth);
            else canvas.DrawPath(WordTableBorderPath(bounds.Left, bounds.Top, bounds.Width, bounds.Height, paint.TopEdge, paint.BottomEdge), null,
                new(WordTableBorder, WordTableBorderWidth, SlideSvgLineCap.Butt, SlideSvgLineJoin.Miter, 4));
            canvas.Save();
            canvas.ClipRect(bounds);
        }

        private sealed class FixedWordDrawing(PageRenderer renderer, PageTarget target) : IWordCompatibilityDrawing
        {
            private FixedPageCanvas? _output;
            private FixedPageCanvas? _body;
            private FixedPageRecording? _recordedBody;
            private bool _repeatedHeader;

            public int? LastPage => target.LastPage;
            public bool IsDrawing => _body is not null;

            public void Begin(PageSetup setup, uint background, bool captureBody, TextPageDecorations? decorations,
                PageHeaderFooter? bands, int displayedNumber, bool firstInSection, ImmutableDictionary<Guid, RasterAsset> assets)
            {
                _recordedBody = null;
                _body = _output = renderer.Begin(target, setup.Width, setup.Height, background);
                if (_output is null) return;
                if (decorations is not null)
                    renderer.DrawWordPageDecorations(_output, setup, decorations, bands, displayedNumber, firstInSection, assets);
                if (captureBody)
                    _body = _recordedBody = new(renderer.Cancellation);
            }

            public void End(FloatingWordPage? floating)
            {
                if (_output is null) return;
                if (_recordedBody is { } body)
                {
                    renderer.DrawFloatingWordObjects(_output, floating!, behind: true);
                    body.Replay(_output, renderer.Cancellation);
                    renderer.DrawFloatingWordObjects(_output, floating!, behind: false);
                }
                target.End();
            }

            public void BeginClip(float left, float top, float right, float bottom)
            {
                if (_body is not { } canvas) return;
                canvas.Save();
                canvas.ClipRect(new FixedPageRect(left, top, right, bottom));
            }

            public void EndClip() => _body?.Restore();

            public void DrawParagraphLine(ParagraphLine line, float x, float y, float width, float? ascent = null,
                Func<int, bool, int>? sourceOffset = null)
            {
                if (_body is { } canvas) renderer.DrawWordParagraphFragment(canvas, line, x, y, width, ascent ?? line.Ascent,
                    _repeatedHeader ? null : renderer.WordTags, sourceOffset);
            }

            public void DrawTextLine(TextLine line, float x, float y, float width, ParagraphAlignment alignment)
            {
                if (_body is { } canvas) renderer.DrawLine(canvas, line, x, y, width, alignment);
            }

            public void DrawColumnRule(float x, float top, float bottom)
            {
                if (_body is not { } canvas) return;
                renderer.SetPaint(FixedPageColor.Rgb(132, 144, 140), width: .65f);
                canvas.DrawLine(x, top, x, bottom, renderer._paint);
            }

            public void BeginTableCell(WordTableCellPaint paint)
            {
                if (_body is { } canvas) BeginWordTableCell(canvas, paint);
            }

            public void BeginTableHeaderRepeat()
            {
                _repeatedHeader = true;
                _body?.BeginArtifact();
            }

            public void EndTableHeaderRepeat()
            {
                _body?.EndArtifact();
                _repeatedHeader = false;
            }

            public void DrawFootnotes(FootnotePages notes, WordAnchorLocator? anchors, float x, float bottom, float width, int page, int label)
                => notes.Draw(_body, anchors, x, bottom, width, page, label);

            public void DrawEndnote(WordAnchorLocator? anchors, NoteLine note, float x, float top, float width, int page, int label)
                => renderer.DrawNoteBody(_body, anchors, note, x, top, width, page, label);

        }
    }
}
