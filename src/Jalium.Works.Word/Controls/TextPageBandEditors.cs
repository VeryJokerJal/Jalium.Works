using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed partial class HeaderFooterTools
    {
        private sealed record ProjectedParagraph(RunningTextParagraph Model, ParagraphAlignment DisplayAlignment);

        private RichTextBox? _headerEditor, _footerEditor;
        private readonly Dictionary<Paragraph, ProjectedParagraph> _headerParagraphs = [], _footerParagraphs = [];
        private bool _renderingBand;

        public WorksCommand FormatHeaderCommand { get; }
        public WorksCommand FormatFooterCommand { get; }

        internal void BindEditors(RichTextBox? header, RichTextBox? footer)
        {
            Rebind(ref _headerEditor, header);
            Rebind(ref _footerEditor, footer);
            ResetEditors();

            void Rebind(ref RichTextBox? current, RichTextBox? next)
            {
                if (current is not null)
                {
                    current.TextChanged -= BandEdited;
                    current.SelectionChanged -= BandSelectionChanged;
                }
                current = next;
                if (next is null) return;
                next.TextChanged += BandEdited;
                next.SelectionChanged += BandSelectionChanged;
            }
        }

        private RichTextBox? Editor(bool header) => header ? _headerEditor : _footerEditor;

        private void ResetEditors()
        {
            RenderBand(header: true);
            RenderBand(header: false);
        }

        private void RenderBand(bool header)
        {
            if (Editor(header) is not { } editor) return;
            var source = DisplayBand(header) ?? new RunningPageText("", WordSdk.DefaultPageBandAlignment(header));
            var flow = new FlowDocument();
            var projections = header ? _headerParagraphs : _footerParagraphs;
            projections.Clear();
            var styles = new TextStyleResolver(_document?.Styles);
            foreach (var content in source.ParagraphsForEditing())
            {
                var model = new TextParagraph(Guid.Empty, [], Alignment: content.Alignment ?? ParagraphAlignment.Left)
                {
                    StyleId = content.StyleId, Layout = content.Layout, ExplicitAlignment = content.Alignment is not null
                };
                var style = styles.ForParagraph(model);
                var alignment = TextStyleResolver.Alignment(model, style);
                var paragraph = new Paragraph { TextAlignment = ToAlignment(alignment) };
                var layout = TextStyleResolver.Layout(model, style);
                ApplyRole(paragraph, ParagraphRole.Body, style: style,
                    layout: layout with { SpaceBefore = layout.SpaceBefore ?? 0, SpaceAfter = layout.SpaceAfter ?? 0 },
                    tabWidth: _document?.DefaultTabWidth);
                foreach (var inline in content.Parts)
                {
                    var format = inline.Format ?? new TextFormat();
                    var effective = styles.EffectiveRun(format, style);
                    paragraph.Inlines.Add(PresentRun(new(RunningPageText.PartTemplate(inline), format), effective));
                }
                flow.Blocks.Add(paragraph);
                projections.Add(paragraph, new(content, alignment));
            }
            _renderingBand = true;
            try { editor.Document = flow; }
            finally { _renderingBand = false; }
        }

        private void BandEdited(object? sender, TextChangedEventArgs e)
        {
            if (!_renderingBand) CaptureBand(ReferenceEquals(sender, _headerEditor));
        }

        private void BandSelectionChanged(object? sender, RoutedEventArgs e)
        {
            if (_renderingBand) return;
            bool header = ReferenceEquals(sender, _headerEditor);
            Notify(header ? nameof(HeaderAlignment) : nameof(FooterAlignment));
            (header ? FormatHeaderCommand : FormatFooterCommand).Requery();
        }

        private void CaptureBand(bool header)
        {
            if (!IsEditable || IsLinked(header) || Editor(header) is not { } editor) return;
            var projections = header ? _headerParagraphs : _footerParagraphs;
            var result = ImmutableArray.CreateBuilder<RunningTextParagraph>();
            RunningTextParagraph? previous = null;
            int length = -1;
            foreach (var visual in editor.Document.Blocks.OfType<Paragraph>())
            {
                var runs = ReadInlines(visual.Inlines).ToArray();
                var template = string.Concat(runs.Select(run => run.Text));
                length += template.Length + 1;
                if (length > RunningPageText.MaximumLength)
                {
                    _owner.Report?.Invoke("页眉或页脚文本最多可填写 4,096 个字符。");
                    RenderBand(header);
                    return;
                }
                var formats = runs.SelectMany(run => Enumerable.Repeat<TextFormat?>(
                    run.Format == new TextFormat() ? null : run.Format, run.Text.Length)).ToArray();
                var alignment = FromAlignment(visual.TextAlignment);
                projections.TryGetValue(visual, out var projection);
                var origin = projection?.Model ?? previous;
                var edited = new RunningTextParagraph(RunningPageText.Parse(template, formats),
                    projection?.DisplayAlignment == alignment ? origin?.Alignment : alignment, origin?.StyleId, origin?.Layout);
                result.Add(edited);
                previous = edited;
            }
            if (result.Count == 0) result.Add(new([], WordSdk.DefaultPageBandAlignment(header)));
            RunningPageText content;
            try { content = RunningPageText.FromParagraphs(result.ToImmutable()); }
            catch (ArgumentException error)
            {
                _owner.Report?.Invoke(error.Message);
                RenderBand(header);
                return;
            }
            if (DisplayBand(header) is { } old && SameBand(old, content)) return;
            UpdateDraft(_draft.WithBand(header, _variant, content));
            Notify(header ? nameof(HeaderAlignment) : nameof(FooterAlignment));
        }

        private static bool SameBand(RunningPageText before, RunningPageText after)
        {
            if (before.Template != after.Template) return false;
            var old = before.ParagraphsForEditing();
            var next = after.FormattedParagraphs;
            return old.Length == next.Length && old.Zip(next).All(pair =>
                pair.First.Alignment == pair.Second.Alignment && pair.First.StyleId == pair.Second.StyleId &&
                pair.First.Layout == pair.Second.Layout && pair.First.Parts.SequenceEqual(pair.Second.Parts));
        }

        private void FormatBand(bool header, object? value)
        {
            if (!IsEditable || IsLinked(header) || Editor(header) is not { } editor || editor.Selection.IsEmpty) return;
            var selection = editor.Selection;
            switch (value)
            {
                case "Bold":
                    selection.ApplyPropertyValue(TextElement.FontWeightProperty,
                        Equals(selection.GetPropertyValue(TextElement.FontWeightProperty), FontWeights.Bold) ? FontWeights.Normal : FontWeights.Bold);
                    break;
                case "Italic":
                    selection.ApplyPropertyValue(TextElement.FontStyleProperty,
                        Equals(selection.GetPropertyValue(TextElement.FontStyleProperty), FontStyles.Italic) ? FontStyles.Normal : FontStyles.Italic);
                    break;
                case "Underline":
                    selection.ApplyPropertyValue(TextElement.TextDecorationsProperty,
                        selection.GetPropertyValue(TextElement.TextDecorationsProperty) is TextDecorationCollection { Count: > 0 }
                            ? new TextDecorationCollection() : TextDecorations.Underline);
                    break;
                default: return;
            }
            CaptureBand(header);
            editor.Focus();
        }
    }
}
