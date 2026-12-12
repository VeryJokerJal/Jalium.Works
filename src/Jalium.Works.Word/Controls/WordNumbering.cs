using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Media.Imaging;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Styling;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private (Guid After, TextListAssignment Next)? _pendingListSplit;

    private static readonly DependencyProperty MarkerTextProperty = DependencyProperty.RegisterAttached(
        "ProjectedListMarker", typeof(string), typeof(WordEditor), new PropertyMetadata(null));

    private readonly record struct SavedTextPosition(Guid Paragraph, int Offset);

    private SavedTextPosition? CaptureTextPosition(TextPointer? position)
    {
        if (position?.Paragraph is not { } paragraph || !_paragraphMap.TryGetValue(paragraph, out var identity))
            return null;
        return new SavedTextPosition(identity.Id, Math.Max(0,
            paragraph.ContentStart.GetOffsetToPosition(position) - ListPrefixLength(paragraph)));
    }

    private static TextPointer? RestoreTextPosition(SavedTextPosition? saved, Dictionary<Guid, Paragraph> projected)
    {
        if (saved is not { } position || !projected.TryGetValue(position.Paragraph, out var paragraph))
            return null;
        int bodyLength = paragraph.ContentStart.GetOffsetToPosition(paragraph.ContentEnd) - ListPrefixLength(paragraph);
        return GetBodyPosition(paragraph, Math.Min(Math.Max(0, bodyLength), position.Offset));
    }

    private static string? MarkerText(Inline inline) => inline.GetValue(MarkerTextProperty) as string;

    private static int ListPrefixLength(Paragraph paragraph) => FirstInline(paragraph.Inlines) switch
    {
        Run run when MarkerText(run) is { } marker && run.Text.StartsWith(marker, StringComparison.Ordinal) => marker.Length,
        InlineUIContainer slot when MarkerText(slot) is not null => 1,
        _ => 0
    };

    private static TextPointer? GetBodyPosition(Paragraph paragraph, int offset)
    {
        int prefix = ListPrefixLength(paragraph);
        if (offset == 0 && prefix != 0 &&
            (FirstInline(paragraph.Inlines) is InlineUIContainer || FirstInline(paragraph.Inlines) is Run { Text.Length: var length } && length == prefix))
        {
            // Jalium resolves an exact inline boundary to the preceding element. Keep edits inside the body.
            var firstBody = LeafInlines(paragraph.Inlines).FirstOrDefault(item => MarkerText(item) is null);
            return firstBody?.ContentStart ?? paragraph.ContentEnd;
        }
        return paragraph.ContentStart.GetPositionAtOffset(prefix + offset);
    }

    private static Inline? FirstInline(IEnumerable<Inline> inlines) => LeafInlines(inlines).FirstOrDefault();

    internal static IEnumerable<Inline> LeafInlines(IEnumerable<Inline> inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Span span)
            {
                foreach (var child in LeafInlines(span.Inlines)) yield return child;
            }
            else yield return inline;
        }
    }

    private void GuardListInput(object sender, TextCompositionEventArgs e)
    {
        MoveCaretOutOfMarker();
        if (!e.Handled && CanEdit && _bodyComposition?.IsComposing != true && e.Text is { Length: > 0 } text &&
            Session?.Snapshot.Document is TextDocument { TrackTextRevisions: true } document &&
            ReadNavigationSelection(document, includeCells: false) is { } range && range.First.Id != range.Last.Id)
        {
            e.Handled = true;
            ApplyTrackedParagraphReplacement(new(range.First.Id, range.Start), new(range.Last.Id, range.End), text);
            return;
        }
        RememberRevisionInput();
    }

    private void MoveCaretOutOfMarker()
    {
        if (!CanEdit || _editor is not { } editor) return;
        var selection = editor.Selection;
        var start = selection.IsEmpty ? editor.CaretPosition ?? selection.Start : selection.Start;
        if (start.Paragraph is not { } paragraph || paragraph.ContentStart.GetOffsetToPosition(start) >= ListPrefixLength(paragraph) ||
            GetBodyPosition(paragraph, 0) is not { } bodyStart)
            return;
        var end = selection.IsEmpty || selection.End.DocumentOffset <= bodyStart.DocumentOffset ? bodyStart : selection.End;
        editor.Selection.Select(bodyStart, end);
        editor.CaretPosition = end;
    }

    private bool HandleNumberingShortcut(KeyEventArgs e)
    {
        _pendingListSplit = null;
        if (e.Key == Key.Enter || e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            MoveCaretOutOfMarker();
        if (e.Key == Key.Back && CanEdit && _editor is { } editable && editable.Selection.IsEmpty &&
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift)) == 0 &&
            editable.CaretPosition is { Paragraph: { } numbered } pointer &&
            _paragraphMap.TryGetValue(numbered, out var active) && active.Numbering is not null &&
            numbered.ContentStart.GetOffsetToPosition(pointer) <= ListPrefixLength(numbered))
        {
            ChangeList("Clear");
            return e.Handled = true;
        }
        if (e.Key is not (Key.Tab or Key.Enter) || !CanEdit || _editor is not { } editor || !editor.Selection.IsEmpty ||
            Session?.Snapshot.Document is not TextDocument document ||
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0 ||
            (editor.CaretPosition ?? editor.Selection.Start)?.Paragraph is not { } paragraph ||
            !_paragraphMap.TryGetValue(paragraph, out var identity) || identity.Numbering is not { } numbering)
            return false;

        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (e.Key == Key.Tab)
        {
            var position = editor.CaretPosition ?? editor.Selection.Start;
            if (paragraph.ContentStart.GetOffsetToPosition(position) > ListPrefixLength(paragraph)) return false;
            ChangeList(shift ? "Promote" : "Demote");
            return e.Handled = true;
        }
        if (shift) return false;

        var model = document.Paragraphs.FirstOrDefault(item => item.Id == identity.Id);
        if (model is null) return false;
        if (model.Runs.All(run => run.Picture is null && run.Text.Length == 0))
        {
            ChangeList("Clear");
            return e.Handled = true;
        }
        _pendingListSplit = (identity.Id, numbering with { ParagraphStyleId = null, FromParagraphStyle = false });
        return false;
    }

    private void ChangeList(string operation)
    {
        if (!CanEdit || _editor is not { } editor || Session?.Snapshot.Document is not TextDocument document)
            return;
        var paragraphs = document.Paragraphs;
        var selection = editor.Selection;
        var first = selection.IsEmpty ? editor.CaretPosition?.Paragraph ?? selection.Start.Paragraph : selection.Start.Paragraph;
        var last = selection.IsEmpty ? first : selection.End.Paragraph;
        var start = IndexOf(first);
        var end = IndexOf(last);
        if (end > start && last is not null && last.ContentStart.GetOffsetToPosition(selection.End) <= ListPrefixLength(last))
            end--;
        end = Math.Max(start, end);

        if (operation == "PictureBullet")
        {
            _ = ChoosePictureBulletAsync(paragraphs[start..(end + 1)].Select(paragraph => paragraph.Id).ToArray());
            return;
        }

        var assignments = ImmutableDictionary.CreateBuilder<Guid, TextListAssignment?>();
        TextListStyle? newStyle = null;
        TextListInstance? newInstance = null;
        var lists = document.Lists.ToDictionary(list => list.Id);
        var definitions = new TextListDefinitions(document);
        var active = paragraphs[start].Numbering;
        switch (operation)
        {
            case "Bullet" or "Numbered":
            {
                var format = operation == "Bullet" ? TextListFormat.Bullet : TextListFormat.Decimal;
                var adjacent = active ?? (start > 0 ? paragraphs[start - 1].Numbering : null);
                if (adjacent is not null && EffectiveLevels(adjacent.ListId).FirstOrDefault(item => item.Level == adjacent.Level) is
                    { PictureBullet: null } existing && existing.Format == format)
                {
                    for (int i = start; i <= end; i++)
                        assignments.Add(paragraphs[i].Id, paragraphs[i].Numbering is { } current && current.ListId == adjacent.ListId
                            ? current : new(adjacent.ListId, adjacent.Level));
                }
                else
                {
                    newStyle = TextListStyle.Create(format);
                    newInstance = new(Guid.NewGuid(), newStyle.Id, []);
                    for (int i = start; i <= end; i++) assignments.Add(paragraphs[i].Id, new(newInstance.Id, 0));
                }
                break;
            }
            case "Promote" or "Demote":
                for (int i = start; i <= end; i++)
                {
                    if (paragraphs[i].Numbering is not { } current) continue;
                    var levels = EffectiveLevels(current.ListId);
                    var nextLevel = operation == "Promote"
                        ? levels.LastOrDefault(level => level.Level < current.Level)
                        : levels.FirstOrDefault(level => level.Level > current.Level);
                    if (nextLevel is not null)
                        assignments.Add(paragraphs[i].Id, new(current.ListId, nextLevel.Level));
                }
                break;
            case "Clear":
                for (int i = start; i <= end; i++)
                    if (paragraphs[i].Numbering is not null) assignments.Add(paragraphs[i].Id, null);
                break;
            case "Restart" when active is not null && lists.TryGetValue(active.ListId, out var original):
            {
                var previous = original.Overrides.FirstOrDefault(item => item.Level == active.Level);
                var next = new TextListLevelOverride(active.Level, 1, previous?.Definition);
                newInstance = original with { Id = Guid.NewGuid(), Overrides = previous is null
                    ? original.Overrides.Add(next) : original.Overrides.Replace(previous, next) };
                RemapRun(newInstance.Id);
                break;
            }
            case "Continue":
            {
                var format = active is null ? TextListFormat.Decimal : EffectiveLevels(active.ListId)
                    .FirstOrDefault(level => level.Level == active.Level)?.Format;
                var prior = paragraphs.Take(start).Reverse().Select(paragraph => paragraph.Numbering)
                    .FirstOrDefault(item => item is not null && item.ListId != active?.ListId
                        && EffectiveLevels(item.ListId).Any(level => level.Level == item.Level && level.Format == format));
                if (prior is null)
                {
                    Report?.Invoke("前面没有可续接的列表。");
                    return;
                }
                if (active is null)
                {
                    for (int i = start; i <= end; i++)
                        if (paragraphs[i].Numbering is null) assignments.Add(paragraphs[i].Id, new(prior.ListId, prior.Level));
                }
                else
                {
                    RemapRun(prior.ListId);
                }
                break;
            }
        }

        if (assignments.Count == 0) return;
        _typingGroup = Guid.Empty;
        if (Execute(new SetTextList(assignments.ToImmutable(), newStyle, newInstance)))
            editor.Focus();

        int IndexOf(Paragraph? paragraph)
        {
            if (paragraph is null || !_paragraphMap.TryGetValue(paragraph, out var item))
                return 0;
            for (int index = 0; index < paragraphs.Length; index++)
                if (paragraphs[index].Id == item.Id)
                    return index;
            return 0;
        }

        IEnumerable<TextListLevel> EffectiveLevels(Guid id) => definitions.ForList(id)?.OfType<TextListLevel>() ?? [];

        void RemapRun(Guid destination)
        {
            var levels = operation == "Restart" ? EffectiveLevels(active!.ListId) : EffectiveLevels(destination);
            var available = levels.Select(level => level.Level).ToArray();
            int limit = end;
            if (start == end)
                while (limit + 1 < paragraphs.Length && paragraphs[limit + 1].Numbering?.ListId == active?.ListId)
                    limit++;
            for (int i = start; i <= limit; i++)
                if (paragraphs[i].Numbering is { } current && current.ListId == active?.ListId)
                    assignments.Add(paragraphs[i].Id, current with { ListId = destination,
                        Level = available.Contains(current.Level) ? current.Level : available[0] });
        }
    }

    private async Task ChoosePictureBulletAsync(IReadOnlyCollection<Guid> paragraphs)
    {
        if (Window.GetWindow(this) is not { } window || Session is not { } session || !TryCommitPendingInput() ||
            session.Snapshot is not { Document: TextDocument document } baseline)
            return;
        var chooser = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择图片项目符号",
            Filter = "PNG 或 JPEG 图片|*.png;*.jpeg;*.jpg"
        };
        if (chooser.ShowDialog(window) != true) return;
        try
        {
            var image = await RasterAsset.OpenAsync(chooser.FileName);
            if (!ReferenceEquals(Session, session) || !CanEdit || session.Snapshot.Revision != baseline.Revision)
                throw new EditConflictException("选择图片时文档已更改，请重新选中列表。");
            var edit = WordSdk.CreatePictureBulletEdit(document, paragraphs, image, Path.GetFileNameWithoutExtension(chooser.FileName));
            _typingGroup = Guid.Empty;
            if (Execute(edit)) Activate();
        }
        catch (Exception error) when (error is not OutOfMemoryException) { Report?.Invoke(error.Message); }
    }

    private static void ProjectListMarker(Paragraph paragraph, TextListMarker marker, TextParagraphLayout layout, TextDocument document,
        WordTextCanvas? canvas)
    {
        if (marker.PictureBullet is { } picture && canvas?.GetListPicture(picture.AssetId) is { } source)
        {
            ProjectPictureMarker(paragraph, marker, layout, document, picture, source);
            return;
        }
        var body = FirstInline(paragraph.Inlines) as Run;
        var family = body?.FontFamily ?? new FontFamily(marker.Font ?? "Segoe UI");
        double size = body?.ReadLocalValue(TextElement.FontSizeProperty) is double bodySize && bodySize > 0 ? bodySize : paragraph.FontSize;
        var weight = body?.FontWeight ?? paragraph.FontWeight;
        var brush = UiState.Brush("#263C2E");
        string label = marker.Text;
        if (marker.Suffix == TextListSuffix.Tab)
        {
            var face = new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal);
            double unit = Math.Max(size / 5, Measure("A\u00A0A") - Measure("AA"));
            double indent = layout.LeftIndent ?? 0, first = indent + (layout.FirstLineIndent ?? 0);
            double labelWidth = Measure(label);
            double textStart = layout.NumberTabAfter(first + labelWidth / DipsPerPoint, document.DefaultTabWidth,
                document.IgnoreHangingIndentForNumberingTab);
            int count = (int)Math.Clamp(Math.Round(((textStart - first) * DipsPerPoint - labelWidth) / unit), 1, 100);
            int before = marker.Alignment switch { TextListAlignment.Right => count - 1, TextListAlignment.Center => (count - 1) / 2, _ => 0 };
            label = new string('\u00A0', before) + label + new string('\u00A0', count - before);

            double Measure(string value) => new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, brush, 1).Width;
        }
        else if (marker.Suffix == TextListSuffix.Space)
            label += '\u00A0';

        if (body is null)
        {
            body = new Run { FontFamily = family, FontSize = size, FontWeight = weight, Foreground = brush };
            paragraph.Inlines.Insert(0, body);
        }
        // Keep the marker and initial body text within one layout run so the formatter can wrap them together.
        body.Text = label + body.Text;
        body.SetValue(MarkerTextProperty, label);
    }

    private static void ProjectPictureMarker(Paragraph paragraph, TextListMarker marker, TextParagraphLayout layout,
        TextDocument document, TextPictureBullet picture, BitmapSource source)
    {
        double indent = (layout.LeftIndent ?? 0) + (layout.FirstLineIndent ?? 0);
        double shift = marker.Alignment switch
        {
            TextListAlignment.Center => picture.Width / 2, TextListAlignment.Right => picture.Width, _ => 0
        };
        double end = indent + picture.Width - shift;
        double gap = marker.Suffix switch
        {
            TextListSuffix.Tab => Math.Max(0, layout.NumberTabAfter(end, document.DefaultTabWidth,
                document.IgnoreHangingIndentForNumberingTab) - end),
            TextListSuffix.Space => paragraph.FontSize / DipsPerPoint * .32,
            _ => 0
        };
        var image = new Image
        {
            Source = source, Width = picture.Width * DipsPerPoint, Height = picture.Height * DipsPerPoint,
            Stretch = Stretch.Fill, IsHitTestVisible = false
        };
        if (!string.IsNullOrWhiteSpace(picture.AlternateText))
            Jalium.UI.Automation.AutomationProperties.SetName(image, picture.AlternateText);
        var slot = new InlineUIContainer(new Border
        {
            Child = image, Width = (picture.Width + gap) * DipsPerPoint, Height = picture.Height * DipsPerPoint,
            Padding = layout.RightToLeft == true ? new Thickness(gap * DipsPerPoint, 0, 0, 0) : new Thickness(0, 0, gap * DipsPerPoint, 0),
            IsHitTestVisible = false
        });
        string side = layout.RightToLeft == true ? "right" : "left";
        Css.SetStyle(slot, FormattableString.Invariant(
            $"display: inline-block; margin-{side}: {-shift * DipsPerPoint}px"));
        slot.SetValue(MarkerTextProperty, marker.Text);
        paragraph.Inlines.Insert(0, slot);
    }
}
