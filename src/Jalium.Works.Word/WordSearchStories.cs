using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    private sealed class SearchSource(WordSearchLocation location, string text, int maximumLength)
    {
        internal WordSearchLocation Location { get; } = location;
        internal string Text { get; } = text;
        internal int MaximumLength { get; } = maximumLength;
        internal TextParagraph? Paragraph { get; init; }
        internal TextStyleResolver? Styles { get; init; }
        internal TextStyleProperties? Style { get; init; }
        internal TextNote? Note { get; init; }
        internal TextCommentMessage? Comment { get; init; }

        internal string? Blocked(TextDocument document, WordSearchMatch match)
        {
            if (document.EditingProtection is { IsActive: true }) return "文档编辑限制保护了此位置。";
            if (document.TrackTextRevisions) return "此位置暂时无法记录文字修订。";
            if (Comment is { } comment && comment.Mentions.Any(mention => mention.Start < match.Start + match.Text.Length &&
                match.Start < mention.Start + mention.Length)) return "匹配文字包含批注中的提及对象。";
            return null;
        }
    }

    private static IEnumerable<SearchSource> SearchSources(TextDocument document, WordSearchScope scope)
    {
        Dictionary<Guid, (Guid Table, Guid Cell, string Label, TextStyleProperties? Style)> cells = [];
        if ((scope & (WordSearchScope.Body | WordSearchScope.Tables)) != 0)
        {
            var styles = new TextStyleResolver(document.Styles);
            if (scope.HasFlag(WordSearchScope.Tables))
            {
                var tableStyles = new TextTableStyleResolver(document.TableStyles);
                for (int index = 0; index < document.Tables.Length; index++)
                {
                    var table = document.Tables[index];
                    var appearance = tableStyles.ForTable(table);
                    foreach (var slot in new TextTableGrid(table).Owners())
                    {
                        string label = $"表格 {index + 1} · 第 {slot.Row + 1} 行 · 第 {slot.Range.Left + 1} 列";
                        var style = appearance.Resolve(slot).Text;
                        foreach (var paragraph in slot.Cell.Paragraphs) cells[paragraph.Id] = (table.Id, slot.Cell.Id, label, style);
                    }
                }
            }
            var body = document.Paragraphs.Select((paragraph, index) => (paragraph.Id, Number: index + 1))
                .ToDictionary(item => item.Id, item => item.Number);
            foreach (var paragraph in ParagraphsInReadingOrder(document))
            {
                if (cells.TryGetValue(paragraph.Id, out var cell))
                    yield return new(new(WordSearchStory.TableCell, cell.Label, paragraph.Id, cell.Table, cell.Cell),
                        paragraph.Text, DocumentValidation.MaximumParagraphCharacters)
                    { Paragraph = paragraph, Styles = styles, Style = styles.ForParagraph(paragraph, cell.Style) };
                else if (scope.HasFlag(WordSearchScope.Body) && body.TryGetValue(paragraph.Id, out int number))
                    yield return new(new(WordSearchStory.Body, $"正文 · 第 {number} 段", paragraph.Id), paragraph.Text,
                        DocumentValidation.MaximumParagraphCharacters)
                    { Paragraph = paragraph, Styles = styles, Style = styles.ForParagraph(paragraph) };
            }
        }
        if (scope.HasFlag(WordSearchScope.PageBands))
        {
            foreach (var source in SearchBands(document.HeaderFooter, null, 1)) yield return source;
            for (int index = 0; index < document.SectionBreaks.Length; index++)
            {
                var section = document.SectionBreaks[index];
                foreach (var source in SearchBands(section.HeaderFooter, section.AfterParagraphId, index + 2)) yield return source;
            }
        }
        if (scope.HasFlag(WordSearchScope.Notes))
        {
            foreach (var entry in TextNotes.Resolve(document))
            {
                var note = entry.Note;
                bool footnote = note.Kind == TextNoteKind.Footnote;
                yield return new(new(footnote ? WordSearchStory.Footnote : WordSearchStory.Endnote,
                    $"{(footnote ? "脚注" : "尾注")} · {entry.Label}", note.ParagraphId, ItemId: note.Id, AnchorOffset: note.Offset),
                    note.Body, TextNotes.MaximumBody) { Note = note };
            }
        }
        if (scope.HasFlag(WordSearchScope.Comments))
        {
            foreach (var thread in document.CommentThreads)
            foreach (var comment in thread.Messages)
                yield return new(new(WordSearchStory.Comment, $"批注 · {comment.Author}", thread.Anchor.CanLocate ? thread.Anchor.ParagraphId : null,
                    ItemId: comment.Id, ContainerId: thread.Id, AnchorOffset: thread.Anchor.Start), comment.Body,
                    TextComments.MaximumBodyLength) { Comment = comment };
        }
        if (scope.HasFlag(WordSearchScope.Shapes))
        {
            foreach (var figure in document.Figures)
            foreach (var source in ShapeSources(figure, figure.Root)) yield return source;
        }
    }

    private static IEnumerable<SearchSource> ShapeSources(TextFigure figure, TextFigureNode node)
    {
        if (node.Kind is TextFigureKind.TextBox or TextFigureKind.WordArt)
        {
            string kind = node.Kind == TextFigureKind.WordArt ? "艺术字" : "文本框";
            string label = string.IsNullOrWhiteSpace(node.Name) ? kind : $"{kind} · {node.Name}";
            yield return new(new(WordSearchStory.Shape, label, figure.AnchorParagraphId, ItemId: node.Id, ContainerId: figure.Root.Id),
                node.Text, 16_384);
        }
        foreach (var child in node.Children)
        foreach (var source in ShapeSources(figure, child)) yield return source;
    }

    private static IEnumerable<SearchSource> SearchBands(PageHeaderFooter? bands, Guid? anchor, int section)
    {
        if (bands is null) yield break;
        foreach ((WordSearchStory story, WordPageBandVariant variant, RunningPageText? band) in new[]
        {
            (WordSearchStory.Header, WordPageBandVariant.Standard, bands.Header),
            (WordSearchStory.Footer, WordPageBandVariant.Standard, bands.Footer),
            (WordSearchStory.Header, WordPageBandVariant.First, bands.FirstHeader),
            (WordSearchStory.Footer, WordPageBandVariant.First, bands.FirstFooter),
            (WordSearchStory.Header, WordPageBandVariant.Even, bands.EvenHeader),
            (WordSearchStory.Footer, WordPageBandVariant.Even, bands.EvenFooter)
        })
        {
            if (band is null) continue;
            string name = (variant == WordPageBandVariant.First ? "首页" : variant == WordPageBandVariant.Even ? "偶数页" : "") +
                (story == WordSearchStory.Header ? "页眉" : "页脚");
            var parts = band.GetParts();
            for (int index = 0; index < parts.Length; index++)
                if (parts[index] is { Kind: RunningField.Text, Literal: { } literal })
                    yield return new(new(story, $"{name} · 第 {section} 节", ContainerId: anchor, BandVariant: variant, FragmentIndex: index),
                        literal, RunningPageText.MaximumLength);
        }
    }

    private sealed class SearchStoryEdits
    {
        private readonly ImmutableArray<DocumentEdit>.Builder _standalone = ImmutableArray.CreateBuilder<DocumentEdit>();
        private readonly Dictionary<Guid, Dictionary<Guid, string>> _shapes = [];
        private readonly Dictionary<Guid, Dictionary<(WordSearchStory, WordPageBandVariant, int), List<WordReplacement>>> _bands = [];

        internal void Add(SearchSource source, List<WordReplacement> rows)
        {
            string changed = Replace(source.Text, rows);
            var location = source.Location;
            if (source.Note is { } note)
                _standalone.Add(new SetTextNote(note with { Body = changed }));
            else if (source.Comment is { } comment)
            {
                var mentions = comment.Mentions.Select(mention => mention with
                {
                    Start = mention.Start + rows.Where(row => row.Match.Start + row.Match.Text.Length <= mention.Start)
                        .Sum(row => row.Replacement.Length - row.Match.Text.Length)
                });
                _standalone.Add(new SetTextCommentBody(location.ContainerId!.Value, comment.Id, comment.Body, changed, [.. mentions]));
            }
            else if (location.Story == WordSearchStory.Shape)
            {
                Guid root = location.ContainerId!.Value;
                if (!_shapes.TryGetValue(root, out var texts)) _shapes.Add(root, texts = []);
                texts.Add(location.ItemId!.Value, changed);
            }
            else
            {
                Guid section = location.ContainerId ?? Guid.Empty;
                if (!_bands.TryGetValue(section, out var parts)) _bands.Add(section, parts = []);
                parts.Add((location.Story, location.BandVariant!.Value, location.FragmentIndex), rows);
            }
        }

        internal ImmutableArray<DocumentEdit> Build(TextDocument document)
        {
            foreach (var figure in document.Figures)
                if (_shapes.TryGetValue(figure.Root.Id, out var texts))
                    _standalone.Add(new SetTextFigure(figure with { Root = UpdateNode(figure.Root, texts) }));
            if (_bands.TryGetValue(Guid.Empty, out var first))
                _standalone.Add(new SetPageHeaderFooter(UpdateBands(document.HeaderFooter!, first)));
            foreach (var section in document.SectionBreaks)
                if (_bands.TryGetValue(section.AfterParagraphId, out var parts))
                    _standalone.Add(new SetTextSectionBreak(section with { HeaderFooter = UpdateBands(section.HeaderFooter!, parts) }));
            return _standalone.ToImmutable();
        }

        private static string Replace(string text, List<WordReplacement> rows)
        {
            var updated = new StringBuilder();
            int start = 0;
            foreach (var row in rows)
            {
                updated.Append(text.AsSpan(start, row.Match.Start - start)).Append(row.Replacement);
                start = row.Match.Start + row.Match.Text.Length;
            }
            return updated.Append(text.AsSpan(start)).ToString();
        }

        private static TextFigureNode UpdateNode(TextFigureNode node, Dictionary<Guid, string> texts)
        {
            if (texts.TryGetValue(node.Id, out string? text)) return node with { Text = text };
            return node.Children.IsEmpty ? node : node with { Children = [.. node.Children.Select(child => UpdateNode(child, texts))] };
        }

        private static PageHeaderFooter UpdateBands(PageHeaderFooter bands,
            Dictionary<(WordSearchStory, WordPageBandVariant, int), List<WordReplacement>> texts)
        {
            return bands with
            {
                Header = Update(bands.Header, WordSearchStory.Header, WordPageBandVariant.Standard),
                Footer = Update(bands.Footer, WordSearchStory.Footer, WordPageBandVariant.Standard),
                FirstHeader = Update(bands.FirstHeader, WordSearchStory.Header, WordPageBandVariant.First),
                FirstFooter = Update(bands.FirstFooter, WordSearchStory.Footer, WordPageBandVariant.First),
                EvenHeader = Update(bands.EvenHeader, WordSearchStory.Header, WordPageBandVariant.Even),
                EvenFooter = Update(bands.EvenFooter, WordSearchStory.Footer, WordPageBandVariant.Even)
            };

            RunningPageText? Update(RunningPageText? band, WordSearchStory story, WordPageBandVariant variant)
            {
                if (band is null || !texts.Keys.Any(key => key.Item1 == story && key.Item2 == variant)) return band;
                var parts = band.GetParts();
                var template = new StringBuilder();
                var edits = new List<(int Start, int Length, string Replacement)>();
                for (int index = 0; index < parts.Length; index++)
                {
                    var part = parts[index];
                    if (part is { Kind: RunningField.Text, Literal: { } literal } && texts.TryGetValue((story, variant, index), out var rows))
                    {
                        if (band.HasFormattedParagraphs)
                            foreach (var row in rows)
                            {
                                int offset = RunningPageText.Escape(literal[..row.Match.Start]).Length;
                                edits.Add((template.Length + offset, RunningPageText.Escape(row.Match.Text).Length,
                                    RunningPageText.Escape(row.Replacement)));
                            }
                        else part = part with { Literal = Replace(literal, rows) };
                    }
                    template.Append(RunningPageText.PartTemplate(part));
                }
                return band.HasFormattedParagraphs ? band.ReplaceFormattedText(edits) : band with { Template = template.ToString() };
            }
        }
    }
}
