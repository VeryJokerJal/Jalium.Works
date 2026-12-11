using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    internal const char PictureReplacement = '\uFFFC';
    private static readonly DependencyProperty ProjectedPictureProperty = DependencyProperty.RegisterAttached(
        "ProjectedPicture", typeof(TextPicture), typeof(WordEditor), new PropertyMetadata(null));
    private static readonly DependencyProperty LiteralPictureCharacterProperty = DependencyProperty.RegisterAttached(
        "LiteralPictureCharacter", typeof(bool), typeof(WordEditor), new PropertyMetadata(false));
    private static readonly DependencyProperty FlowBreakMarkerProperty = DependencyProperty.RegisterAttached(
        "FlowBreakMarker", typeof(char), typeof(WordEditor), new PropertyMetadata('\n'));

    private Inline PresentInline(TextRun run, WordTextCanvas? canvas, double width)
    {
        if (run.ContentControl is { } control) return PresentContentControl(control, canvas, width);
        if (run.Equation is { } equation) return PresentEquation(equation, canvas, width);
        if (run.Picture is not { } picture)
            return PresentTabRun(run);

        Inline marker = canvas is not null && (picture.Svg is not null || picture.LinkTarget is not null || canvas.HasPictureAsset(picture.AssetId))
            ? WordTextCanvas.CreatePictureSlot(picture, width)
            : new Run(PictureReplacement.ToString())
            {
                FontFamily = new FontFamily(canvas?.ObjectFontFamily ?? WordTextCanvas.DefaultObjectFont),
                Foreground = TryFindResource("Works.Accent") as Brush ?? UiState.Brush("#226349")
            };
        marker.SetValue(ProjectedPictureProperty, picture);
        string name = picture.AlternateText.Length > 0 ? picture.AlternateText : "正文图片";
        AutomationProperties.SetName(marker, picture.Anchor is not null ? "浮动图片锚点 · " + name : name);
        return marker;
    }

    private static bool HasUncachedPictures(ImmutableArray<TextParagraph> paragraphs) =>
        paragraphs.Any(paragraph => paragraph.Runs.Any(run =>
            (run.Picture ?? run.ContentControl?.Picture) is { AssetId: var asset } picture && asset == Guid.Empty &&
            (picture.LinkTarget is not null || picture.Svg is not null)));

    internal static TextPicture? ProjectedPicture(Inline inline) => inline.GetValue(ProjectedPictureProperty) as TextPicture;
    private static bool IsLiteralPictureCharacter(Run run) => run.GetValue(LiteralPictureCharacterProperty) is true;

    private IEnumerable<Inline> ProjectRun(TextRun run, WordTextCanvas? canvas, double width, TextFormat? effective = null)
    {
        if (run.ContentControl is not null || run.Equation is not null || run.Picture is not null ||
            !run.Text.Contains(PictureReplacement) && !run.Text.Contains(TextColumnLayout.Break) && !run.Text.Contains(TextParagraphPagination.PageBreak))
        {
            yield return effective is not null ? PresentTabRun(run, effective) : PresentInline(run, canvas, width);
            yield break;
        }

        int start = 0;
        for (int marker = 0; marker < run.Text.Length; marker++)
        {
            char character = run.Text[marker];
            if (character is not (PictureReplacement or TextColumnLayout.Break or TextParagraphPagination.PageBreak)) continue;
            if (marker > start) yield return PresentTabRun(run with { Text = run.Text[start..marker] }, effective);
            if (character != PictureReplacement)
            {
                var line = new LineBreak();
                line.SetValue(FlowBreakMarkerProperty, character);
                AutomationProperties.SetName(line, character == TextParagraphPagination.PageBreak ? "分页符" : "分栏符");
                yield return line;
            }
            else
            {
                var literal = PresentRun(run with { Text = PictureReplacement.ToString() }, effective);
                literal.SetValue(LiteralPictureCharacterProperty, true);
                yield return literal;
            }
            start = marker + 1;
        }
        if (start < run.Text.Length) yield return PresentTabRun(run with { Text = run.Text[start..] }, effective);
    }

    private void KeepMarkerOnParagraphSplit(KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !CanEdit || _editor is not { } editor || !editor.Selection.IsEmpty ||
            (editor.CaretPosition ?? editor.Selection.Start) is not { Parent: Run run, Offset: 0 } ||
            run.Parent is not Paragraph paragraph || ProjectedPicture(run) is null && ProjectedEquation(run) is null &&
            ProjectedContentControl(run) is null && !IsLiteralPictureCharacter(run))
            return;

        // Jalium clones a run split at its start. Move the split point to a plain
        // empty run so the following one-position picture run retains its identity.
        var boundary = new Run();
        _projecting = true;
        try
        {
            paragraph.Inlines.InsertBefore(run, boundary);
            editor.CaretPosition = boundary.ContentEnd;
            editor.Selection.Select(boundary.ContentEnd, boundary.ContentEnd);
        }
        finally { _projecting = false; }
    }

    private void OpenPictureMarker(object sender, MouseButtonEventArgs e)
    {
        if (_editor is not { } editor) return;
        var position = e.GetPosition(editor);
        if (editor is WordTextCanvas tableCanvas && tableCanvas.InlineCellAt(position) is not null) return;
        var pictureSlot = (editor as WordTextCanvas)?.PictureAt(position);
        var marker = pictureSlot ?? editor.GetPositionFromPoint(position, false)?.Parent as Inline;
        if (marker is null) return;
        if (ProjectedContentControl(marker) is { } control)
        {
            _tools.ContentControls.Show(control.Id);
            e.Handled = true;
            return;
        }
        if (marker is Run equationRun && ProjectedEquation(equationRun) is { } equation)
        {
            _tools.Equations.Show(equation.Id);
            e.Handled = true;
            return;
        }
        if (ProjectedPicture(marker) is not { } picture ||
            pictureSlot is null && marker is Run run && !run.Text.Contains(PictureReplacement))
            return;
        _tools.Pictures.Show(picture.Id);
        e.Handled = true;
    }

    private bool HandlePictureClipboard(KeyEventArgs e)
    {
        if (e.KeyboardModifiers != ModifierKeys.Control) return false;
        if (e.Key == Key.V && TryPasteClipboardContent())
            return e.Handled = true;
        return _editor is { } editor && e.Key is Key.C or Key.X &&
            (e.Key != Key.X || CanEdit) && CopyWithoutPictures(editor, e.Key == Key.X) && (e.Handled = true);
    }

    private bool CopyWithoutPictures(RichTextBox editor, bool cut)
    {
        var selection = editor.Selection;
        string text = selection.Text;
        if (!selection.IsEmpty && text.Contains(PictureReplacement))
        {
            int start = selection.Start.DocumentOffset, end = selection.End.DocumentOffset;
            var replacementCharacters = new List<bool>();
            TextPicture? pictureOnly = null;
            foreach (var paragraph in editor.Document.Blocks.OfType<Paragraph>())
            {
                if (paragraph.ContentEnd.DocumentOffset <= start) continue;
                if (paragraph.ContentStart.DocumentOffset >= end) break;
                foreach (var inline in LeafInlines(paragraph.Inlines))
                {
                    int offset = inline.ContentStart.DocumentOffset;
                    var picture = ProjectedPicture(inline);
                    if (inline is InlineUIContainer)
                    {
                        if (offset >= start && offset < end) RecordReplacement(picture);
                    }
                    else if (inline is Run run && run.Text.Contains(PictureReplacement))
                    {
                        for (int index = Math.Max(0, start - offset); index < Math.Min(run.Text.Length, end - offset); index++)
                            if (run.Text[index] == PictureReplacement) RecordReplacement(picture);
                    }
                }
            }
            void RecordReplacement(TextPicture? picture)
            {
                replacementCharacters.Add(picture is not null);
                if (text.Length == 1) pictureOnly = picture;
            }

            if (!replacementCharacters.Contains(true)) return false;
            if (cut)
            {
                Report?.Invoke("含图片的选区可复制文字。使用图片属性移除图片。");
                return true;
            }

            if (pictureOnly is not null)
            {
                CopyPicture(pictureOnly);
                return true;
            }
            var content = new System.Text.StringBuilder(text.Length);
            int replacement = 0;
            foreach (char character in text)
                if (character != PictureReplacement || replacement < replacementCharacters.Count && !replacementCharacters[replacement++])
                    content.Append(character);
            // Picture-only selection never replaces clipboard contents with marker text.
            if (content.Length > 0)
            {
                Clipboard.SetText(content.ToString());
                SetStatus("已复制选区文字。图片可从图片属性单独复制。");
            }
            return true;
        }
        return false;
    }

    private void SetPictureClipboardMenu(RichTextBox editor)
    {
        // A host can supply its own context menu through the replaceable editor template.
        if (ContextMenuService.GetContextMenu(editor) is not null) return;
        var copy = new WorksCommand(() => { if (!CopyWithoutPictures(editor, cut: false)) editor.Copy(); }, () => !editor.Selection.IsEmpty);
        var cut = new WorksCommand(() => { if (!CopyWithoutPictures(editor, cut: true)) editor.Cut(); }, () => CanEdit && !editor.Selection.IsEmpty);
        var paste = new WorksCommand(() => { if (!TryPasteClipboardContent()) editor.Paste(); },
            () => CanPasteBody && (Clipboard.ContainsText() || WorksClipboardHost.HasRichOrImageClipboard()));
        var select = new WorksCommand(editor.SelectAll);
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "剪切", InputGestureText = "Ctrl+X", Command = cut });
        menu.Items.Add(new MenuItem { Header = "复制", InputGestureText = "Ctrl+C", Command = copy });
        menu.Items.Add(new MenuItem { Header = "粘贴", InputGestureText = "Ctrl+V", Command = paste });
        menu.Items.Add(new MenuItem { Header = "全选", InputGestureText = "Ctrl+A", Command = select });
        menu.Opened += (_, _) => { cut.Requery(); copy.Requery(); paste.Requery(); };
        ContextMenuService.SetContextMenu(editor, menu);
    }

    private static string StripPictureCharacters(string text) => text.Replace(PictureReplacement.ToString(), "", StringComparison.Ordinal);

    private static int TextOffset(ImmutableArray<TextRun> runs, int documentOffset)
    {
        if (documentOffset < 0)
            return documentOffset;
        int text = 0;
        foreach (var run in runs)
        {
            if (documentOffset == 0)
                break;
            if (run.Picture is not null)
                documentOffset--;
            else
            {
                int take = Math.Min(documentOffset, run.Text.Length);
                text += take;
                documentOffset -= take;
            }
        }
        return documentOffset == 0 ? text : -1;
    }

    private static int RichTextOffset(ImmutableArray<TextRun> runs, int textOffset, bool afterPicture)
    {
        int position = 0;
        foreach (var run in runs)
        {
            if (run.Picture is not null)
            {
                if (textOffset == 0 && !afterPicture)
                    break;
                position++;
            }
            else
            {
                if (textOffset < run.Text.Length)
                    return position + textOffset;
                textOffset -= run.Text.Length;
                position += run.Text.Length;
            }
        }
        return position;
    }
}
