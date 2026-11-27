using Jalium.Works.Engine;
using SkiaSharp;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private static readonly SKColor NoteInk = new(43, 69, 55);
        private const float NotePoints = 9.5f;

        private static string NoteDestination(Guid id, bool source) => source ? $"note-source-{id:N}" : $"note-body-{id:N}";

        private void DrawNoteReference(SKCanvas canvas, Guid id, GlyphPiece span, float x, float baseline)
        {
            float size = span.Font!.Size;
            float y = baseline - size * .43f;
            canvas.DrawText(span.Text, x, y, SKTextAlign.Left, span.Font, _paint);
            canvas.DrawNamedDestinationAnnotation(new SKPoint(x, y - size), NoteDestination(id, source: true));
            canvas.DrawLinkDestinationAnnotation(SKRect.Create(x, y - size, Math.Max(span.Width, 3), size + 2), NoteDestination(id, source: false));
        }

        private void DrawNoteBody(SKCanvas? canvas, WordAnchorLocator? anchors, NoteLine item, float x, float top, float width, int page, int label)
        {
            if (item.First)
            {
                anchors?.AddPoint(new WordLayoutAnchor(item.Id, 0, WordAnchorKind.NoteContent), page, label, top);
                if (canvas is not null)
                {
                    canvas.DrawNamedDestinationAnnotation(new SKPoint(x, top), NoteDestination(item.Id, source: false));
                    canvas.DrawLinkDestinationAnnotation(SKRect.Create(x, top, Math.Min(width, 40), item.Line.Height), NoteDestination(item.Id, source: true));
                }
            }
            if (canvas is not null) DrawLine(canvas, item.Line, x, top, width, ParagraphAlignment.Left);
        }

        private TextLine[] NoteContent(TextNoteEntry entry, float width, TextPunctuationCompression? compression) =>
            WordLines([new TextPiece(entry.Label + ".  ", null, NotePoints, NoteInk, Bold: true),
                new TextPiece(entry.Note.Body, null, NotePoints, NoteInk)], Math.Max(1, width), NotePoints,
                punctuationCompression: compression).ToArray();

        private sealed class FootnotePages(PageRenderer renderer, TextDocument document,
            IReadOnlyDictionary<Guid, TextNoteEntry> definitions)
        {
            private const float SeparatorHeight = 9;
            private readonly Queue<PendingNote> _pending = new();
            private readonly List<NoteLine> _page = [];
            private readonly HashSet<Guid> _scheduled = [];
            private float _used;

            internal bool HasContinuation => _pending.Count > 0;
            internal bool OnPage => _page.Count > 0;
            internal float Height => OnPage ? _used + SeparatorHeight : 0;

            internal void Start(float bodyHeight, bool continuationOnly)
            {
                _page.Clear();
                _used = 0;
                float capacity = Math.Max(0, bodyHeight * (continuationOnly ? .88f : .39f) - SeparatorHeight);
                while (_pending.TryPeek(out var current))
                {
                    if (!Continue(current, capacity - _used, false, _page.Count == 0)) break;
                    _pending.Dequeue();
                }
            }

            internal bool Reserve(IEnumerable<Guid> references, float bodyEnd, float pageTop, float pageBottom, float width, bool firstBody,
                bool commit = true)
            {
                var fresh = references.Distinct().Where(id => definitions[id].Note.Kind == TextNoteKind.Footnote && !_scheduled.Contains(id))
                    .Select(id => new PendingNote(id, renderer.NoteContent(definitions[id], width, document.PunctuationCompression)))
                    .ToArray();
                if (fresh.Length == 0) return true;
                float minimum = fresh.Sum(item => item.Lines[0].Height);
                float space = Math.Min(pageBottom - bodyEnd, (pageBottom - pageTop) * .43f) - SeparatorHeight - _used;
                if (minimum > space && firstBody)
                    space = Math.Min(pageBottom - bodyEnd - SeparatorHeight - _used, minimum);
                if (minimum > space) return false;
                if (!commit) return true;
                foreach (var item in fresh)
                {
                    minimum -= item.Lines[0].Height;
                    float previous = _used;
                    if (!Continue(item, space - minimum, true, forceFirst: false)) _pending.Enqueue(item);
                    space -= _used - previous;
                    _scheduled.Add(item.Id);
                }
                return true;
            }

            internal void Draw(SKCanvas? canvas, WordAnchorLocator? anchors, float x, float bottom, float width, int page, int label)
            {
                if (!OnPage) return;
                float y = bottom - Height;
                if (canvas is not null && (document.NoteSettings?.ShowFootnoteSeparator != false || _page[0].Continuation))
                {
                    renderer.SetPaint(new SKColor(116, 133, 122));
                    canvas.DrawLine(x, y + 3, x + (_page[0].Continuation ? width : Math.Min(112, width / 2)), y + 3, renderer._paint);
                }
                y += SeparatorHeight;
                foreach (var line in _page)
                {
                    renderer.DrawNoteBody(canvas, anchors, line, x, y, width, page, label);
                    y += line.Line.Height;
                }
            }

            private bool Continue(PendingNote note, float available, bool sourcePage, bool forceFirst)
            {
                while (note.At < note.Lines.Length)
                {
                    var line = note.Lines[note.At];
                    if (line.Height > available && !forceFirst) return false;
                    _page.Add(new(note.Id, line, note.At == 0, !sourcePage));
                    _used += line.Height;
                    available -= line.Height;
                    note.At++;
                    forceFirst = false;
                }
                return true;
            }

            private sealed class PendingNote(Guid id, TextLine[] lines)
            {
                internal Guid Id { get; } = id;
                internal TextLine[] Lines { get; } = lines;
                internal int At { get; set; }
            }
        }

        private sealed record NoteLine(Guid Id, TextLine Line, bool First, bool Continuation = false);
    }
}
