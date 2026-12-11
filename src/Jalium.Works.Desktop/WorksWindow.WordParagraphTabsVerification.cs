#if WORKS_VERIFY_WORD_TYPOGRAPHY
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Media;
using Jalium.UI.Threading;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private const string WordTabVerificationText = "Price\t42";
    private static readonly TextTabStop WordTabStartingStop = new(48, TextTabAlignment.Right, TextTabLeader.Dot);

    private async Task VerifyWordParagraphTabsAsync()
    {
        int exitCode = 1;
        try
        {
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            if (_model.ActiveTab is not { Editor: WordEditor editor } tab ||
                tab.Session.Snapshot is not { Document: TextDocument original } initial ||
                Environment.GetEnvironmentVariable("JALIUM_WORKS_DATA") is not { Length: > 0 } profile)
                throw new InvalidOperationException("The Word tab fixture was not opened in its workspace.");
            string path = Path.Combine(Path.GetFullPath(profile), "word-paragraph-tabs.docx");
            if (tab.Session.Path != path || original.Paragraphs.Length != 3 ||
                original.Paragraphs[0].Text != WordTabVerificationText || original.Paragraphs[1].Text != WordTabVerificationText ||
                original.Paragraphs[0].Layout?.Tabs.SequenceEqual([WordTabStartingStop]) != true ||
                original.Paragraphs[1].Layout is not null || original.Paragraphs[2].Text != "Unchanged paragraph")
                throw new InvalidOperationException("Expected a fresh copy of the Word tab fixture.");

            Console.WriteLine("WORD_TABS_OPEN");
            await AwaitWordTabGestureAsync("window-ready");
            SelectParagraph(editor, 0);
            ExecuteWordTypographyCommand(editor, "PART_ParagraphFormat");
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();
            ExecuteWordTypographyCommand(editor, "PART_ParagraphTabsTab");
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();

            var ruler = WordTypographyPart<WordParagraphRuler>(editor, "PART_ParagraphRuler");
            var originalMarker = FindWordTabMarker(ruler) ??
                throw new InvalidOperationException("The ruler did not realize the initial tab stop.");
            if (originalMarker.Stop != WordTabStartingStop)
                throw new InvalidOperationException($"The initial ruler mark did not preserve its position and style: {originalMarker.Stop}.");
            if (originalMarker.Template?.FindName("RightStop", originalMarker) is not Jalium.UI.Controls.Shapes.Path
                { Visibility: Visibility.Visible, Stroke: not null })
                throw new InvalidOperationException("The ruler did not show the right-aligned tab glyph in its theme.");
            if (ruler.Template?.FindName("PART_TabTrack", ruler) is not Canvas { ActualWidth: >= 140 } track)
                throw new InvalidOperationException("The ruler did not lay out a usable tab track.");
            Console.WriteLine(FormattableString.Invariant($"WORD_TABS_DRAG {WordTabPoint(originalMarker)} {Math.Round(track.ActualWidth * .12):F0}"));
            await AwaitWordTabGestureAsync("dragged");
            var moved = FindWordTabMarker(ruler)?.Stop;
            if (tab.Session.Snapshot.Revision != initial.Revision || moved is not
                { Position: >= 60 and <= 180, Alignment: TextTabAlignment.Right, Leader: TextTabLeader.Dot })
                throw new InvalidOperationException($"Dragging did not stage a moved, right-aligned dotted tab: {moved}.");
            ExecuteWordTypographyCommand(editor, "PART_ApplyParagraphFormat");
            if (tab.Session.Snapshot is not { Document: TextDocument afterDrag } dragged || dragged.Revision != initial.Revision + 1 ||
                afterDrag.Paragraphs[0].Layout?.Tabs.SequenceEqual([moved]) != true || afterDrag.Paragraphs[1].Layout is not null)
                throw new InvalidOperationException("Applying the drag did not replace only the first paragraph's tab stop in one revision.");

            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            SelectParagraph(editor, 1);
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();
            if (FindWordTabMarker(ruler) is not null)
                throw new InvalidOperationException("The second paragraph still displayed the first paragraph's tab stop.");
            var position = WordTypographyPart<TextBox>(editor, "PART_ParagraphTabPosition");
            var alignment = WordTypographyPart<ComboBox>(editor, "PART_ParagraphTabAlignment");
            var leader = WordTypographyPart<ComboBox>(editor, "PART_ParagraphTabLeader");
            alignment.SelectedIndex = (int)TextTabAlignment.Right;
            leader.SelectedIndex = (int)TextTabLeader.Dot;
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();
            string typed = moved.Position.ToString("0.##", CultureInfo.CurrentCulture);
            var store = WordTypographyPart<WorkButton>(editor, "PART_StoreParagraphTab");
            Console.WriteLine($"WORD_TABS_INPUT {WordTabPoint(position)} {WordTabPoint(store)} {typed}");
            await AwaitWordTabGestureAsync("typed");
            if (tab.Session.Snapshot.Revision != dragged.Revision || position.Text != typed || FindWordTabMarker(ruler)?.Stop != moved)
                throw new InvalidOperationException("Numeric input did not stage the same tab stop without changing the revision.");
            ExecuteWordTypographyCommand(editor, "PART_ApplyParagraphFormat");
            if (tab.Session.Snapshot is not { Document: TextDocument afterEntry } typedSnapshot || typedSnapshot.Revision != dragged.Revision + 1 ||
                afterEntry.Paragraphs.Take(2).Any(paragraph => paragraph.Layout?.Tabs.SequenceEqual([moved]) != true) ||
                afterEntry.Paragraphs[2] != original.Paragraphs[2])
                throw new InvalidOperationException("Applying the typed stop did not update only the second paragraph.");

            var save = DocumentStore.PreflightSave(tab.Session, path);
            if (save is not { IsOriginal: true, State: SavePreflightState.Ready or SavePreflightState.PreservesSource } ||
                !await _model.SaveAsync(tab, saveAs: false) || tab.Session.IsDirty)
                throw new InvalidOperationException($"The tab fixture did not save in place: {save.State} {save.Code} {save.Message}");

            VerifyWordTabXml(path, moved);
            await using var initialLayoutSession = WordSdk.FromDocument(original);
            await using var reopened = await WordSdk.OpenAsync(path);
            var loaded = WordSdk.GetDocument(reopened);
            var beforeLayout = await WordSdk.GetPageTextLayoutAsync(initialLayoutSession, 1);
            var afterLayout = await WordSdk.GetPageTextLayoutAsync(reopened, 1);
            var start = ValueBounds(beforeLayout, original.Paragraphs[0]);
            var first = ValueBounds(afterLayout, loaded.Paragraphs[0]);
            var second = ValueBounds(afterLayout, loaded.Paragraphs[1]);
            if (first.X <= start.X + 5 || Math.Abs(first.X - second.X) > .05 ||
                Math.Abs(first.Width - second.Width) > .05 || first.Y >= second.Y)
                throw new InvalidOperationException($"The reopened tab values do not have the same updated horizontal layout: {start}, {first}, {second}.");

            Console.WriteLine("WORD_TABS_NATIVE_VERIFIED");
            exitCode = 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Word paragraph tab verification failed: {error}");
        }
        Application.Current!.Shutdown(exitCode);
    }

    private void SelectParagraph(WordEditor editor, int ordinal)
    {
        UpdateLayout();
        var body = WordTypographyPart<RichTextBox>(editor, "PART_Text");
        var paragraph = body.Document.Blocks.OfType<Paragraph>().ElementAt(ordinal);
        body.CaretPosition = paragraph.ContentStart;
        body.Selection.Select(paragraph.ContentStart, paragraph.ContentStart);
    }

    private string WordTabPoint(FrameworkElement part)
    {
        if (!part.IsVisible || !part.IsEnabled || part.ActualWidth <= 0 || part.ActualHeight <= 0)
            throw new InvalidOperationException($"Cannot target {part.GetType().Name} for a physical gesture.");
        var point = part.TranslatePoint(new(part.ActualWidth / 2, part.ActualHeight / 2), this);
        return FormattableString.Invariant($"{Math.Round(point.X):F0} {Math.Round(point.Y):F0}");
    }

    private static WordParagraphRulerTabThumb? FindWordTabMarker(DependencyObject visual)
    {
        if (visual is WordParagraphRulerTabThumb { IsVisible: true } marker) return marker;
        int count = VisualTreeHelper.GetChildrenCount(visual);
        for (int index = 0; index < count; index++)
            if (VisualTreeHelper.GetChild(visual, index) is { } child && FindWordTabMarker(child) is { } match)
                return match;
        return null;
    }

    private static async Task AwaitWordTabGestureAsync(string expected)
    {
        string? actual = await Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromSeconds(15));
        if (actual != expected)
            throw new InvalidOperationException($"Expected physical gesture {expected}, received {actual ?? "end of input"}.");
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
    }

    private static LayoutRect ValueBounds(WordPageTextLayout layout, TextParagraph paragraph) =>
        layout.GetSelectionBounds(new(paragraph.Id, 6), new(paragraph.Id, 8)).Single();

    private static void VerifyWordTabXml(string path, TextTabStop stop)
    {
        XNamespace word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        using var package = ZipFile.OpenRead(path);
        using var part = package.GetEntry("word/document.xml")!.Open();
        var paragraphs = XDocument.Load(part).Root!.Element(word + "body")!.Elements(word + "p").ToArray();
        int position = (int)Math.Round(stop.Position * 20, MidpointRounding.AwayFromZero);
        if (paragraphs.Length != 3 || paragraphs[2].Element(word + "pPr")?.Element(word + "tabs") is not null)
            throw new InvalidDataException("The saved document changed the other paragraph's tab settings.");
        foreach (var paragraph in paragraphs.Take(2))
        {
            var tab = paragraph.Element(word + "pPr")?.Element(word + "tabs")?.Elements(word + "tab").Single();
            if ((int?)tab?.Attribute(word + "pos") != position || (string?)tab?.Attribute(word + "val") != "right" ||
                (string?)tab?.Attribute(word + "leader") != "dot" || paragraph.Elements(word + "r").Elements(word + "tab").Count() != 1)
                throw new InvalidDataException("The saved document did not preserve the exact tab stop, leader, and in-text tab.");
        }
    }
}
#endif
