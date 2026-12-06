using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private enum WordFlowBreak { None, Column, Page }
        private readonly record struct WordFlowFragment(ImmutableArray<TextPiece> Pieces, WordFlowBreak BreakAfter);
        private static readonly char[] WordFlowBreaks = [TextColumnLayout.Break, TextParagraphPagination.PageBreak];

        // Text, note references and images consume separate cursor positions, even when they share a document offset.
        private sealed class WordColumnCursor
        {
            private readonly List<Segment> _segments = [];
            private readonly List<WordCharacterPicture> _characterPictures = [];
            private int _segment, _position;

            internal IReadOnlyList<WordCharacterPicture> CharacterPictures => _characterPictures;
            internal int Length { get; }

            internal WordColumnCursor(IEnumerable<TextPiece> pieces)
            {
                int offset = 0;
                foreach (var piece in pieces)
                {
                    if (piece.Picture is { Model.Anchor: { } anchor } picture)
                    {
                        if (FollowsWordCharacter(anchor)) _characterPictures.Add(new(picture, offset));
                        continue;
                    }

                    bool marker = piece.NoteId.HasValue || piece.Picture is not null && piece.ContentControl is null;
                    int length = marker ? 1 : piece.Text.Length;
                    if (length == 0) continue;
                    _segments.Add(new(piece, offset, offset + length, marker));
                    offset += length;
                }
                Length = offset;
            }

            internal IEnumerable<TextPiece> Remaining()
            {
                for (int index = _segment; index < _segments.Count; index++)
                {
                    var segment = _segments[index];
                    if (segment.Marker) yield return segment.Piece with { SourceStart = segment.End };
                    else
                    {
                        int start = Math.Max(_position, segment.Start);
                        bool gap = index > 0 && start == segment.Start && segment.Piece.SourceStart >= 0 &&
                            _segments[index - 1].Piece is { SourceStart: >= 0 } preceding &&
                            segment.Piece.SourceStart > preceding.SourceStart + preceding.Text.Length;
                        yield return segment.Piece with
                        {
                            Text = segment.Piece.Text[(start - segment.Start)..], SourceStart = start, SourceDiscontinuity = gap
                        };
                    }
                }
            }

            internal int SourceOffset(int position, bool leading = false)
            {
                if (position < 0 || _segments.Count == 0) return -1;
                int index = _segment;
                while (index < _segments.Count - 1 && (_segments[index].End < position ||
                    leading && _segments[index].End == position)) index++;
                var segment = _segments[index];
                // Printed author labels and removed text only occupy positions in the layout cursor.
                if (segment.Piece.AnnotationAt >= 0) return segment.Piece.AnnotationAt;
                return segment.Piece.SourceStart + (segment.Marker ? 0 : position - segment.Start);
            }

            internal void Advance(int position)
            {
                if (position <= _position) return;
                _position = position;
                while (_segment < _segments.Count && _segments[_segment].End <= position) _segment++;
            }

            private readonly record struct Segment(TextPiece Piece, int Start, int End, bool Marker);
        }

        private static IEnumerable<WordFlowFragment> WordFlowFragments(IEnumerable<TextPiece> pieces)
        {
            var current = ImmutableArray.CreateBuilder<TextPiece>();
            foreach (var piece in pieces)
            {
                int offset = piece.NoteId is not null ? -1 : piece.Text.IndexOfAny(WordFlowBreaks);
                if (offset < 0)
                {
                    current.Add(piece);
                    continue;
                }

                int start = 0;
                for (; offset >= 0; offset = piece.Text.IndexOfAny(WordFlowBreaks, start))
                {
                    if (offset > start) current.Add(Slice(start, offset));
                    yield return new(current.ToImmutable(), piece.Text[offset] == TextParagraphPagination.PageBreak
                        ? WordFlowBreak.Page : WordFlowBreak.Column);
                    current.Clear();
                    start = offset + 1;
                }
                if (start < piece.Text.Length) current.Add(Slice(start, piece.Text.Length));

                TextPiece Slice(int start, int end) => piece with
                {
                    Text = piece.Text[start..end],
                    SourceStart = piece.SourceStart < 0 ? -1 : piece.SourceStart + start
                };
            }
            yield return new(current.ToImmutable(), WordFlowBreak.None);
        }
    }
}
