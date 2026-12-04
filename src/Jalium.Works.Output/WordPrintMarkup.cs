using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private sealed record WordRevisionMark(TextRevision Revision, uint Ink, string Label);

        private sealed class WordParagraphMarks(IEnumerable<WordRevisionMark> changes)
        {
            private readonly ILookup<int, WordRevisionMark> _at = changes
                .OrderBy(change => change.Revision.Length).ToLookup(change => change.Revision.Start);

            internal IEnumerable<WordRevisionMark> At(int offset) => _at[offset];

            internal IEnumerable<int> Cuts => _at.SelectMany(group =>
                group.Select(change => group.Key + change.Revision.Length).Prepend(group.Key));
        }

        private sealed class WordPrintMarkup
        {
            private static readonly uint[] Inks = [0xffa02a48, 0xff216851, 0xff285698, 0xff684199, 0xff8f4c19, 0xff245c6a];
            private readonly Dictionary<Guid, WordParagraphMarks> _paragraphs;

            internal WordPrintMarkup(ImmutableArray<TextRevision> revisions)
            {
                var authors = revisions.Select(item => item.Author).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                    .Select((author, index) => (author, ink: Inks[index % Inks.Length]))
                    .ToDictionary(item => item.author, item => item.ink, StringComparer.Ordinal);
                var moves = revisions.Select(item => item.MoveId).OfType<Guid>().Distinct()
                    .Select((id, index) => (id, number: (index + 1).ToString(CultureInfo.InvariantCulture)))
                    .ToDictionary(item => item.id, item => item.number);
                _paragraphs = revisions.GroupBy(item => item.ParagraphId).ToDictionary(group => group.Key, group =>
                    new WordParagraphMarks(group.Select(item => new WordRevisionMark(item, authors[item.Author], Label(item)))));

                string Label(TextRevision change)
                {
                    string operation = change.Kind switch
                    {
                        TextRevisionKind.Insertion => "+",
                        TextRevisionKind.Deletion => "-",
                        TextRevisionKind.Formatting => "Format",
                        TextRevisionKind.MoveFrom => "Move from " + moves[change.MoveId!.Value],
                        _ => "Move to " + moves[change.MoveId!.Value]
                    };
                    return $"[{operation} {change.Author}] ";
                }
            }

            internal WordParagraphMarks? For(Guid paragraphId) => _paragraphs.GetValueOrDefault(paragraphId);
        }

        private static string RemovedText(string text) => text
            .Replace(TextParagraphPagination.PageBreak.ToString(), "[page break]", StringComparison.Ordinal)
            .Replace(TextColumnLayout.Break.ToString(), "[column break]", StringComparison.Ordinal)
            .Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal)
            .Replace("\n", "[line break]", StringComparison.Ordinal).Replace("\t", "[tab]", StringComparison.Ordinal);

        private static void DrawRevisionMark(FixedPageCanvas canvas, GlyphPiece span, float left, float baseline)
        {
            if (span.RevisionMark is not { } mark || span.Width <= 0) return;
            float right = left + span.Width;
            var ink = new FixedPagePaint(mark.Ink, .75f);
            switch (mark.Revision.Kind)
            {
                case TextRevisionKind.Deletion:
                case TextRevisionKind.MoveFrom:
                    float strike = baseline + (span.Font?.Metrics.Ascent ?? -10) * .34f;
                    canvas.DrawLine(left, strike, right, strike, ink);
                    break;
                case TextRevisionKind.MoveTo:
                    canvas.DrawLine(left, baseline + 1.3f, right, baseline + 1.3f, ink);
                    canvas.DrawLine(left, baseline + 2.8f, right, baseline + 2.8f, ink);
                    break;
                case TextRevisionKind.Formatting:
                    for (float start = left; start < right; start += 3.2f)
                        canvas.DrawLine(start, baseline + 2.25f, Math.Min(start + 1.85f, right), baseline + 2.25f, ink);
                    break;
                default:
                    canvas.DrawLine(left, baseline + 1.5f, right, baseline + 1.5f, ink);
                    break;
            }
        }
    }
}
