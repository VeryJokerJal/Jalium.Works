using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal enum WordAnchorKind { Paragraph, NoteReference, NoteContent }
internal readonly record struct WordLayoutAnchor(Guid Paragraph, int Offset, WordAnchorKind Kind = WordAnchorKind.Paragraph);
internal readonly record struct WordAnchorPage(int Page, int PageLabel, float Top);
internal sealed record WordAnchorLayout(int PageCount, ImmutableDictionary<WordLayoutAnchor, WordAnchorPage> Locations);

public static partial class DocumentOutput
{
    internal static async Task<WordAnchorLayout> LocateWordAnchorsAsync(DocumentSnapshot snapshot,
        IEnumerable<WordLayoutAnchor> anchors, CancellationToken cancellationToken)
    {
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("仅文字文档支持段落导航。", nameof(snapshot));
        var locator = new WordAnchorLocator(anchors);
        await FixedLayoutRenderGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var renderer = new PageRenderer(snapshot, cancellationToken);
                int pages = renderer.LocateWordAnchors(document, locator);
                return new WordAnchorLayout(pages, locator.Complete());
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { FixedLayoutRenderGate.Release(); }
    }

    private sealed class WordAnchorLocator(IEnumerable<WordLayoutAnchor> anchors)
    {
        private readonly HashSet<WordLayoutAnchor> _explicit = anchors.Where(anchor => anchor.Kind != WordAnchorKind.Paragraph).ToHashSet();
        private readonly Dictionary<Guid, Pending> _pending = anchors.Where(anchor => anchor.Kind == WordAnchorKind.Paragraph).GroupBy(anchor => anchor.Paragraph)
            .ToDictionary(group => group.Key, group => new Pending(group.Select(anchor => anchor.Offset).Distinct().Order().ToArray()));
        private readonly ImmutableDictionary<WordLayoutAnchor, WordAnchorPage>.Builder _locations =
            ImmutableDictionary.CreateBuilder<WordLayoutAnchor, WordAnchorPage>();

        internal void AddLine(Guid paragraph, int sourceEnd, int page, int pageLabel, float top)
        {
            if (!_pending.TryGetValue(paragraph, out var pending) || pending.Index == pending.Offsets.Length) return;
            var location = new WordAnchorPage(page, pageLabel, top);
            pending.Last = location;
            while (pending.Index < pending.Offsets.Length &&
                (pending.Offsets[pending.Index] == 0 || pending.Offsets[pending.Index] < sourceEnd))
                _locations.Add(new(paragraph, pending.Offsets[pending.Index++]), location);
        }

        internal ImmutableDictionary<WordLayoutAnchor, WordAnchorPage> Complete()
        {
            foreach (var (paragraph, item) in _pending)
            {
                if (item.Last is not { } last) continue;
                for (int index = item.Index; index < item.Offsets.Length; index++)
                    _locations.Add(new(paragraph, item.Offsets[index]), last);
            }
            return _locations.ToImmutable();
        }

        internal void AddPoint(WordLayoutAnchor anchor, int page, int pageLabel, float top)
        {
            if (_explicit.Remove(anchor)) _locations.Add(anchor, new(page, pageLabel, top));
        }

        private sealed class Pending(int[] offsets)
        {
            internal int[] Offsets { get; } = offsets;
            internal int Index;
            internal WordAnchorPage? Last;
        }
    }

    private sealed partial class PageRenderer
    {
        internal int LocateWordAnchors(TextDocument document, WordAnchorLocator locator) =>
            LayoutText(null, document, document.GetSectionLayouts(), 0, locator);

        private static IEnumerable<(string Value, int End)> SourceElements(TextPiece piece)
        {
            if (piece.NoteId.HasValue)
            {
                yield return (piece.Text, piece.SourceStart);
                yield break;
            }
            var elements = StringInfo.GetTextElementEnumerator(piece.Text);
            while (elements.MoveNext())
            {
                string source = elements.GetTextElement();
                int end = piece.SourceStart < 0 ? -1 : piece.SourceStart + elements.ElementIndex + source.Length;
                string value = source[0] is '\r' or '\n' or '\f' or '\u0085' or '\u2028' or '\u2029' ? "\n" : source;
                yield return (value, end);
            }
        }
    }
}
