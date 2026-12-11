#if WORKS_VERIFY_WORD_TYPOGRAPHY
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Input;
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
            if (tab.Session.Path != path || original.Paragraphs.Length != 5 ||
                original.Paragraphs[0].Text != WordTabVerificationText || original.Paragraphs[1].Text != WordTabVerificationText ||
                original.Paragraphs[0].Layout?.Tabs.SequenceEqual([WordTabStartingStop]) != true ||
                original.Paragraphs[1].Layout is not null || original.Paragraphs[2].Text != "Unchanged paragraph" ||
                original.Paragraphs[3].Text != "Fee\tMay\t12,50" || original.Paragraphs[3].Proofing?.Language != "de-DE" ||
                original.Paragraphs[4].Text != "A\t\tB")
                throw new InvalidOperationException("Expected a fresh copy of the Word tab fixture.");

            if (editor.Template?.FindName("PART_DocumentFontSurface", editor) is not Border fontSurface)
                throw new InvalidOperationException("The active Word template is missing its document font surface.");
            if (fontSurface.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The closed document font dialog covers the editor.");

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
            if (originalMarker.Template?.FindName("RightStop", originalMarker) is not Jalium.UI.Shapes.Path
                { Visibility: Visibility.Visible, Stroke: not null })
                throw new InvalidOperationException("The ruler did not show the right-aligned tab glyph in its theme.");
            if (ruler.Template?.FindName("PART_TabTrack", ruler) is not Canvas { ActualWidth: >= 140 } track)
                throw new InvalidOperationException("The ruler did not lay out a usable tab track.");
            await VerifyWordTabDragAsync(originalMarker, track.ActualWidth * .12);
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

            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();
            VerifyContinuousTabStops(editor, moved);
            VerifyContinuousAmount(editor, "12,50");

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

            ExecuteWordTypographyCommand(editor, "PART_LayoutRibbonTab");
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();
            ExecuteWordTypographyCommand(editor, "PART_FontOpen");
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();
            if (fontSurface.Visibility != Visibility.Visible)
                throw new InvalidOperationException("The document font dialog did not open.");
            ExecuteWordTypographyCommand(editor, "PART_FontDismiss");
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            if (fontSurface.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The document font dialog did not release the editor.");

            var body = WordTypographyPart<WordTextCanvas>(editor, "PART_Text");
            var amount = body.Document.Blocks.OfType<Paragraph>().ElementAt(3);
            var from = amount.ContentStart.GetPositionAtOffset(8)!;
            body.Selection.Select(from, amount.ContentStart.GetPositionAtOffset(10)!);
            body.Selection.Text = "7284";
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();
            VerifyContinuousAmount(editor, "7284,50");
            if (tab.Session.Snapshot.Document is not TextDocument changed || changed.Paragraphs[3].Text != "Fee\tMay\t7284,50" ||
                changed.Paragraphs[3].Layout?.Tabs.Length != 3 || !tab.Session.Undo())
                throw new InvalidOperationException("Editing the decimal amount lost its original tab settings or undo.");
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();
            VerifyContinuousAmount(editor, "12,50");
            Console.WriteLine("WORD_CONTINUOUS_TAB_EDIT_OK");
            await VerifyWordCellTabsAsync(editor, tab.Session);
            Console.WriteLine("WORD_FONT_SURFACE_NATIVE_OK");
            Console.WriteLine("WORD_TABS_NATIVE_VERIFIED");
            exitCode = 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Word paragraph tab verification failed: {error}");
        }
        Application.Current!.Shutdown(exitCode);
    }

    private static void VerifyContinuousTabStops(WordEditor editor, TextTabStop moved)
    {
        var body = WordTypographyPart<WordTextCanvas>(editor, "PART_Text");
        foreach (var paragraph in body.Document.Blocks.OfType<Paragraph>().Take(2))
        {
            if (new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text != WordTabVerificationText)
                throw new InvalidOperationException("The continuous editor changed the tab into display characters.");
            var start = paragraph.ContentStart.GetCharacterRect(LogicalDirection.Forward);
            var tab = paragraph.ContentStart.GetPositionAtOffset(5)!.GetCharacterRect(LogicalDirection.Forward);
            var end = paragraph.ContentEnd.GetCharacterRect(LogicalDirection.Backward);
            var actual = (end.Right - start.Left) * .75;
            Console.WriteLine(FormattableString.Invariant($"WORD_TAB_SCREEN target={moved.Position:F2} actual={actual:F2} start={start} tab={tab} end={end}"));
            if (start.IsEmpty || end.IsEmpty || tab.Width < 1 || Math.Abs(actual - moved.Position) > 1)
                throw new InvalidOperationException("The right-aligned amount in the continuous editor missed its tab stop.");
        }
        var compact = body.Document.Blocks.OfType<Paragraph>().ElementAt(4);
        var column = body.Document.Blocks.OfType<Paragraph>().First().ContentStart.GetCharacterRect(LogicalDirection.Forward);
        var firstLetter = compact.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        var secondLetter = compact.ContentStart.GetPositionAtOffset(3)!.GetCharacterRect(LogicalDirection.Forward);
        double indent = (firstLetter.Left - column.Left) * .75;
        double lastStop = (secondLetter.Left - column.Left) * .75;
        Console.WriteLine(FormattableString.Invariant($"WORD_TAB_COMPACT indent={indent:F2} last={lastStop:F2}"));
        if (Math.Abs(indent - 18) > .25 || Math.Abs(lastStop - 73) > .25)
            throw new InvalidOperationException("Consecutive tabs in a hanging indent skipped a closely spaced stop.");
        Console.WriteLine("WORD_CONTINUOUS_TABS_OK");
    }

    private static void VerifyContinuousAmount(WordEditor editor, string amount)
    {
        var body = WordTypographyPart<WordTextCanvas>(editor, "PART_Text");
        var paragraph = body.Document.Blocks.OfType<Paragraph>().ElementAt(3);
        VerifyAmountPositions(paragraph, amount);
    }

    private static void VerifyAmountPositions(Paragraph paragraph, string amount)
    {
        var displayed = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
        if (displayed != $"Fee\tMay\t{amount}") throw new InvalidOperationException($"Unexpected amount row: {displayed}.");
        var start = paragraph.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        var label = paragraph.ContentStart.GetPositionAtOffset(4)!.GetCharacterRect(LogicalDirection.Forward);
        var last = paragraph.ContentStart.GetPositionAtOffset(7)!.GetCharacterRect(LogicalDirection.Backward);
        var comma = paragraph.ContentStart.GetPositionAtOffset(displayed.IndexOf(','))!.GetCharacterRect(LogicalDirection.Forward);
        double center = ((label.Left + last.Right) / 2 - start.Left) * .75;
        double radix = (comma.Left - start.Left) * .75;
        Console.WriteLine(FormattableString.Invariant($"WORD_TAB_DECIMAL amount={amount} center={center:F2} radix={radix:F2}"));
        if (label.IsEmpty || comma.IsEmpty || Math.Abs(center - 96) > 1 || Math.Abs(radix - 204) > 1)
            throw new InvalidOperationException("The centered label or decimal separator missed its stop in the continuous editor.");
    }

    private async Task VerifyWordCellTabsAsync(WordEditor editor, DocumentSession session)
    {
        var document = (TextDocument)session.Snapshot.Document;
        var source = document.Paragraphs[3];
        var cell = new TextTableCell(Guid.NewGuid(), [TextParagraph.Create(source.Text) with
            { Layout = source.Layout, Proofing = source.Proofing }]);
        var table = new TextTable(Guid.NewGuid(), document.Paragraphs[^1].Id, [320], [new(Guid.NewGuid(), [cell])]);
        var inserted = session.Execute(new ReplaceParagraphs(document.Paragraphs, [table]));
        if (!inserted.Changed) throw new InvalidOperationException("The table tab fixture was not inserted.");

        var body = WordTypographyPart<WordTextCanvas>(editor, "PART_Text");
        for (int i = 0; i < 100 && body.LocateInlineCell(table.Id, cell.Id) is null; i++)
            await Task.Delay(50);
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        UpdateLayout();
        var placement = body.LocateInlineCell(table.Id, cell.Id) ??
            throw new InvalidOperationException("The paragraph tab fixture did not lay out its table cell.");
        var bounds = placement.Bounds;
        var target = body.TranslatePoint(new(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2), this);
        Console.WriteLine(FormattableString.Invariant($"WORD_TABS_CELL {Math.Round(target.X * DpiScale):F0} {Math.Round(target.Y * DpiScale):F0}"));
        await AwaitWordTabGestureAsync("cell");
        UpdateLayout();
        var cellEditor = WordTypographyPart<WordTextCanvas>(editor, "PART_CellEditor");
        if (!cellEditor.IsVisible || session.Snapshot.Revision != inserted.Revision)
            throw new InvalidOperationException("The in-place cell editor did not open cleanly.");
        VerifyAmountPositions(cellEditor.Document.Blocks.OfType<Paragraph>().Single(), "12,50");
        Console.WriteLine("WORD_CONTINUOUS_CELL_TABS_OK");
    }

    private void SelectParagraph(WordEditor editor, int ordinal)
    {
        UpdateLayout();
        var body = WordTypographyPart<RichTextBox>(editor, "PART_Text");
        var paragraph = body.Document.Blocks.OfType<Paragraph>().ElementAt(ordinal);
        body.CaretPosition = paragraph.ContentStart;
        body.Selection.Select(paragraph.ContentStart, paragraph.ContentStart);
    }

    private async Task VerifyWordTabDragAsync(WordParagraphRulerTabThumb marker, double distance)
    {
        Point target = WordTabDipPoint(marker);
        bool downOnMarker = false;
        bool observing = true;
        int starts = 0, deltas = 0, completions = 0;
        MouseEventHandler move = (_, e) => TraceMouse("move", e);
        MouseButtonEventHandler down = (_, e) =>
        {
            downOnMarker = e.ChangedButton == MouseButton.Left && WordTabHit(marker, e.OriginalSource);
            TraceMouse("down", e);
        };
        MouseButtonEventHandler up = (_, e) => TraceMouse("up", e);
        marker.DragStarted += (_, e) =>
        {
            if (!observing) return;
            starts++;
            Console.WriteLine(FormattableString.Invariant($"Word tab drag started: {e.HorizontalOffset:F2}, {e.VerticalOffset:F2}."));
        };
        marker.DragDelta += (_, e) =>
        {
            if (!observing) return;
            deltas++;
            Console.WriteLine(FormattableString.Invariant($"Word tab drag delta: {e.HorizontalChange:F2}, {e.VerticalChange:F2}."));
        };
        marker.DragCompleted += (_, e) =>
        {
            if (!observing) return;
            completions++;
            Console.WriteLine(FormattableString.Invariant($"Word tab drag completed: {e.HorizontalChange:F2}, {e.VerticalChange:F2}, canceled={e.Canceled}."));
        };
        marker.LostMouseCapture += (_, e) => TraceMouse("lost capture", e);
        AddHandler(PreviewMouseMoveEvent, move, handledEventsToo: true);
        AddHandler(PreviewMouseDownEvent, down, handledEventsToo: true);
        AddHandler(PreviewMouseUpEvent, up, handledEventsToo: true);
        try
        {
            Console.WriteLine(FormattableString.Invariant($"Word tab target DIP {target.X:F2}, {target.Y:F2}; DPI scale {DpiScale:F4}; hit {WordTabSource(HitTest(target)?.VisualHit)}."));
            Console.WriteLine(FormattableString.Invariant($"WORD_TABS_DRAG {WordTabPoint(marker)} {Math.Round(distance * DpiScale):F0}"));
            bool hit = false;
            for (int attempt = 0; attempt < 3 && !hit; attempt++)
            {
                await AwaitWordTabGestureAsync("aim");
                Point pointer = Mouse.GetPosition(this);
                hit = WordTabHit(marker, Mouse.DirectlyOver);
                Console.WriteLine(FormattableString.Invariant($"Word tab pointer DIP {pointer.X:F2}, {pointer.Y:F2}; over {WordTabSource(Mouse.DirectlyOver)}; hit {WordTabSource(HitTest(pointer)?.VisualHit)}."));
                Console.WriteLine(FormattableString.Invariant($"WORD_TABS_HIT {(hit ? "yes" : "no")} {Math.Round((target.X - pointer.X) * DpiScale):F0} {Math.Round((target.Y - pointer.Y) * DpiScale):F0}"));
            }
            if (!hit) throw new InvalidOperationException("The physical mouse did not reach the tab-stop handle.");

            await AwaitWordTabGestureAsync("pressed");
            Console.WriteLine($"Word tab press: on marker={downOnMarker}, starts={starts}, dragging={marker.IsDragging}, captured={WordTabSource(Mouse.Captured)}.");
            if (!downOnMarker || starts != 1 || !marker.IsDragging)
                throw new InvalidOperationException("The physical mouse press did not start the intended tab-stop drag.");
            Console.WriteLine("WORD_TABS_PRESSED");
            await AwaitWordTabGestureAsync("dragged");
            Console.WriteLine($"Word tab release: deltas={deltas}, completions={completions}, dragging={marker.IsDragging}, captured={WordTabSource(Mouse.Captured)}.");
        }
        finally
        {
            observing = false;
            RemoveHandler(PreviewMouseMoveEvent, move);
            RemoveHandler(PreviewMouseDownEvent, down);
            RemoveHandler(PreviewMouseUpEvent, up);
        }

        void TraceMouse(string action, MouseEventArgs e)
        {
            if (!observing) return;
            Console.WriteLine(FormattableString.Invariant($"Word tab mouse {action}: {e.Position.X:F2}, {e.Position.Y:F2}; source {WordTabSource(e.OriginalSource)}; captured {WordTabSource(Mouse.Captured)}."));
        }
    }

    private static bool WordTabHit(FrameworkElement target, object? source)
    {
        for (var visual = source as DependencyObject; visual is not null; visual = VisualTreeHelper.GetParent(visual))
            if (ReferenceEquals(visual, target)) return true;
        return false;
    }

    private static string WordTabSource(object? item) => item switch
    {
        FrameworkElement { Name.Length: > 0 } part => $"{part.GetType().Name}/{part.Name}",
        null => "none",
        _ => item.GetType().Name
    };

    private string WordTabPoint(FrameworkElement part)
    {
        var point = WordTabDipPoint(part);
        return FormattableString.Invariant($"{Math.Round(point.X * DpiScale):F0} {Math.Round(point.Y * DpiScale):F0}");
    }

    private Point WordTabDipPoint(FrameworkElement part)
    {
        if (!part.IsVisible || !part.IsEnabled || part.ActualWidth <= 0 || part.ActualHeight <= 0)
            throw new InvalidOperationException($"Cannot target {part.GetType().Name} for a physical gesture.");
        return part.TranslatePoint(new(part.ActualWidth / 2, part.ActualHeight / 2), this);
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
        if (paragraphs.Length != 5 || paragraphs[2].Element(word + "pPr")?.Element(word + "tabs") is not null ||
            paragraphs.Skip(3).Any(paragraph => paragraph.Elements(word + "r").Elements(word + "tab").Count() != 2))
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
