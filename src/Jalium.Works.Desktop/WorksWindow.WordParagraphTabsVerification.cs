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
            if (tab.Session.Path != path || original.Paragraphs.Length != 11 ||
                original.Paragraphs[0].Text != WordTabVerificationText || original.Paragraphs[1].Text != WordTabVerificationText ||
                original.Paragraphs[0].Layout?.Tabs.SequenceEqual([WordTabStartingStop]) != true ||
                original.Paragraphs[1].Layout is not null || original.Paragraphs[2].Text != "Unchanged paragraph" ||
                original.Paragraphs[3].Text != "Fee\tMay\t12,50" || original.Paragraphs[3].Proofing?.Language != "de-DE" ||
                original.Paragraphs[4].Text != "A\t\tB" ||
                original.Paragraphs[6].Text != "Name\tשלום\tערך 12.30" || original.Paragraphs[8].Text != "Tax\tسعر 345.60" ||
                original.Paragraphs[9].Layout?.RightToLeft != false || original.Paragraphs[10].Layout?.RightToLeft != true)
                throw new InvalidOperationException("Expected a fresh copy of the Word tab fixture.");

            if (editor.Template?.FindName("PART_DocumentFontSurface", editor) is not Border fontSurface)
                throw new InvalidOperationException("The active Word template is missing its document font surface.");
            if (fontSurface.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The closed document font dialog covers the editor.");

            Console.WriteLine(FormattableString.Invariant($"WORD_TABS_OPEN {DpiScale:F4}"));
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
            await VerifyDirectionEditAsync(editor, tab.Session, ruler);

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
            VerifyTabFieldLayout(editor, loaded, afterLayout);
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
            await VerifyTabFieldEditAsync(editor, tab.Session);
            Console.WriteLine("WORD_CONTINUOUS_TAB_EDIT_OK");
            await VerifyTabFieldClipboardAsync(body, tab.Session);
            await VerifyWordCellTabsAsync(editor, tab.Session);
            await VerifyWordPageFieldCaretAsync(editor, tab.Session);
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

    private async Task VerifyDirectionEditAsync(WordEditor editor, DocumentSession session, WordParagraphRuler ruler)
    {
        SelectParagraph(editor, 9);
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        ExecuteWordTypographyCommand(editor, "PART_ParagraphGeometryTab");
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        UpdateLayout();
        var rtl = WordTypographyPart<WorkButton>(editor, "PART_ParagraphDirectionRtl");
        var ltr = WordTypographyPart<WorkButton>(editor, "PART_ParagraphDirectionLtr");
        var initial = session.Snapshot;
        var original = ((TextDocument)initial.Document).Paragraphs[9];
        if (!ltr.IsCurrent || rtl.IsCurrent || ruler.RightToLeft || original.Layout is not { } layout)
            throw new InvalidOperationException("The paragraph direction did not initialize from the explicit LTR override.");
        var marker = FindWordTabMarker(ruler) ?? throw new InvalidOperationException("Missing direction test tab stop.");
        double before = WordTabDipPoint(marker).X;
        Console.WriteLine($"WORD_DIRECTION_RTL {WordTabPoint(rtl)}");
        await AwaitWordTabGestureAsync("rtl");
        UpdateLayout();
        double after = WordTabDipPoint(marker).X;
        if (session.Snapshot.Revision != initial.Revision || !rtl.IsCurrent || ltr.IsCurrent || !ruler.RightToLeft ||
            after <= before + 60 || marker.Stop.Position != 72)
            throw new InvalidOperationException($"Changing the direction did not mirror the ruler draft: {before}, {after}.");
        var apply = WordTypographyPart<WorkButton>(editor, "PART_ApplyParagraphFormat");
        Console.WriteLine($"WORD_DIRECTION_APPLY {WordTabPoint(apply)}");
        await AwaitWordTabGestureAsync("apply");
        var changed = ((TextDocument)session.Snapshot.Document).Paragraphs[9];
        if (session.Snapshot.Revision != initial.Revision + 1 ||
            changed != (original with { Layout = layout with { RightToLeft = true } }))
            throw new InvalidOperationException("Applying RTL changed more than the paragraph direction.");
        if (!session.Undo()) throw new InvalidOperationException("The RTL paragraph could not be undone.");
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        if (((TextDocument)session.Snapshot.Document).Paragraphs[9] != original || !session.Redo())
            throw new InvalidOperationException("Undo failed to restore explicit LTR or the redo history.");
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        UpdateLayout();
        if (((TextDocument)session.Snapshot.Document).Paragraphs[9] != changed || !rtl.IsCurrent || !ruler.RightToLeft)
            throw new InvalidOperationException("Redo did not restore the paragraph and ruler direction.");
        Console.WriteLine("WORD_DIRECTION_EDIT_OK");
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
        var tables = body.GetTableCacheStatistics();
        if (tables.Bands.RetainedEntries == 0 || tables.Bands.EstimatedRetainedBytes <= 0)
            throw new InvalidOperationException($"Missing visible table drawing. {tables.Bands}");
        body.ConfigureTableCache(new(1, 1), tables.Images.Budget, tables.Glyphs.Budget);
        body.InvalidateVisual();
        for (int attempt = 0; attempt < 50 && body.GetTableCacheStatistics().Bands.OversizedEntries == 0; attempt++)
            await Task.Delay(40);
        var trimmed = body.GetTableCacheStatistics().Bands;
        if (trimmed.RetainedEntries != 0 || trimmed.ByteLimitEvictions == 0 || trimmed.OversizedEntries == 0 ||
            body.LocateInlineCell(table.Id, cell.Id)?.Bounds != bounds)
            throw new InvalidOperationException($"Changing the drawing budget affected the inline table. {trimmed}");
        body.ConfigureTableCache(tables.Bands.Budget, tables.Images.Budget, tables.Glyphs.Budget);
        body.ClearTableCache();
        Console.WriteLine($"WORD_TABLE_CACHE_OK bytes={tables.Bands.EstimatedRetainedBytes} evicted={trimmed.ByteLimitEvictions}");
        Console.WriteLine("WORD_CONTINUOUS_CELL_TABS_OK");
    }

    private static void VerifyTabFieldLayout(WordEditor editor, TextDocument document, WordPageTextLayout page)
    {
        var body = WordTypographyPart<WordTextCanvas>(editor, "PART_Text");
        var rows = body.Document.Blocks.OfType<Paragraph>().ToArray();
        double origin = rows[0].ContentStart.GetCharacterRect(LogicalDirection.Forward).Left;
        for (int index = 5; index < 11; index++)
        {
            var source = document.Paragraphs[index];
            var from = new TextRangePoint(source.Id, 0);
            var to = new TextRangePoint(source.Id, source.Text.Length);
            if (new TextRange(rows[index].ContentStart, rows[index].ContentEnd).Text != source.Text ||
                page.GetSelectionText(to, from) != source.Text)
                throw new InvalidOperationException("Reopening or selecting a tabbed field changed the logical text.");
        }

        if (rows[9].FlowDirection != FlowDirection.RightToLeft || rows[10].FlowDirection != FlowDirection.RightToLeft)
            throw new InvalidOperationException("The editable paragraphs did not receive the RTL layout.");
        CheckFields("editor", Editable);
        CheckFields("page", Fixed);
        Console.WriteLine("WORD_FIELD_LAYOUT_OK");

        LayoutRect Editable(int row, int offset)
        {
            var box = rows[row].ContentStart.GetPositionAtOffset(offset)!.GetCharacterRect(LogicalDirection.Forward);
            if (box.IsEmpty) throw new InvalidOperationException($"Missing character bounds at {row}/{offset}.");
            return new((box.Left - origin) * .75, box.Top * .75, box.Width * .75, box.Height * .75);
        }

        LayoutRect Fixed(int row, int offset)
        {
            var id = document.Paragraphs[row].Id;
            var box = page.GetSelectionBounds(new(id, offset), new(id, offset + 1)).Single();
            return box with { X = box.X - document.Page.Left };
        }

        void CheckFields(string view, Func<int, int, LayoutRect> box)
        {
            var longRow = document.Paragraphs[5].Text;
            var mixedRow = document.Paragraphs[6].Text;
            var reflowRow = document.Paragraphs[7].Text;
            int tab = longRow.IndexOf('\t');
            var prefix = box(5, tab - 1);
            var word = box(5, tab + 1);
            // Jalium's selection rectangle is at least one DIP even for a
            // subpixel tab. Compare the two neighboring glyph positions.
            double gap = word.X - prefix.Right;
            var amount = box(5, longRow.IndexOf('.'));
            var first = box(6, mixedRow.IndexOf('\t') + 1);
            var last = box(6, mixedRow.LastIndexOf('\t') - 1);
            var point = box(6, mixedRow.IndexOf('.'));
            var left = box(7, reflowRow.IndexOf('\t') + 1);
            var next = box(7, reflowRow.LastIndexOf('\t') + 1);
            var arabic = box(8, document.Paragraphs[8].Text.IndexOf('\t') + 1);
            double center = (first.Right + last.X) / 2;
            var latin = box(9, 2);
            var hebrew = box(9, 4);
            var price = box(10, 0);
            var radix = box(10, 7);
            double column = document.Page.Width - document.Page.Left - document.Page.Right;
            Console.WriteLine(FormattableString.Invariant($"WORD_DIRECTION_LAYOUT {view} column={column:F2} latin={latin.Right:F2} hebrew={hebrew.Right:F2} price={price.Right:F2} radix={radix.X:F2}"));
            if (latin.X <= hebrew.Right || Math.Abs(latin.Right - column + 24) > 1 ||
                Math.Abs(price.Right - column + 12) > 1 || Math.Abs(radix.X - column + 136) > 1)
                throw new InvalidOperationException($"The {view} did not use the right edge for mixed text, indentation and the decimal tab.");
            Console.WriteLine(FormattableString.Invariant($"WORD_FIELD_LAYOUT {view} gap={gap:F2} amount={amount.X:F2} center={center:F2} decimal={point.X:F2} first={left.X:F2} next={next.X:F2} right={arabic.Right:F2}"));
            if (gap is < 0 or > .25 || Math.Abs(prefix.Y - word.Y) > .25 || amount.Y <= word.Y || Math.Abs(amount.X - 410) > 1)
                throw new InvalidOperationException($"A long wrapped field changed the tab or next decimal stop in the {view}.");
            if (first.X <= last.X || Math.Abs(center - 105) > 1 || Math.Abs(point.X - 250) > 1 || Math.Abs(arabic.Right - 184) > 1)
                throw new InvalidOperationException($"A mixed-direction field missed its position in the {view}.");
            if (next.Y <= left.Y || Math.Abs(left.X - 230) > 1 || Math.Abs(next.X - 230) > 1)
                throw new InvalidOperationException($"The next tab did not use the new line's origin in the {view}.");
        }
    }

    private async Task VerifyTabFieldEditAsync(WordEditor editor, DocumentSession session)
    {
        var body = WordTypographyPart<WordTextCanvas>(editor, "PART_Text");
        var paragraph = Row();
        string previous = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
        body.Selection.Select(paragraph.ContentStart.GetPositionAtOffset(4)!,
            paragraph.ContentStart.GetPositionAtOffset(previous.LastIndexOf('\t'))!);
        body.Selection.Text = "OK";
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        UpdateLayout();
        var shortRow = Row();
        const string shortened = "Key\tOK\t5.60";
        var first = shortRow.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        var point = shortRow.ContentStart.GetPositionAtOffset(shortened.IndexOf('.'))!.GetCharacterRect(LogicalDirection.Forward);
        double actual = (point.Left - first.Left) * .75;
        Console.WriteLine(FormattableString.Invariant($"WORD_FIELD_SHRINK decimal={actual:F2}"));
        if (session.Snapshot.Document is not TextDocument changed || changed.Paragraphs[7].Text != shortened ||
            changed.Paragraphs[7].Layout?.Tabs.Length != 2 || Math.Abs(actual - 420) > 1 || !session.Undo())
            throw new InvalidOperationException("Shortening the middle field did not restore the second tab stop on the first line.");
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        UpdateLayout();
        var restored = Row();
        var start = restored.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        var value = restored.ContentStart.GetPositionAtOffset(previous.LastIndexOf('\t') + 1)!.GetCharacterRect(LogicalDirection.Forward);
        double position = (value.Left - start.Left) * .75;
        Console.WriteLine(FormattableString.Invariant($"WORD_FIELD_UNDO start={position:F2} wrapped={value.Top > start.Top}"));
        if (new TextRange(restored.ContentStart, restored.ContentEnd).Text != previous ||
            value.Top <= start.Top || Math.Abs(position - 230) > 1)
            throw new InvalidOperationException("Undo did not restore the tab after a soft line wrap.");
        Console.WriteLine("WORD_FIELD_REFLOW_OK");

        Paragraph Row() => body.Document.Blocks.OfType<Paragraph>().ElementAt(7);
    }

    private static async Task VerifyTabFieldClipboardAsync(WordTextCanvas body, DocumentSession session)
    {
        var snapshot = session.Snapshot;
        var document = (TextDocument)snapshot.Document;
        body.Focus();
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        foreach (int index in new[] { 6, 8, 7, 10 })
        {
            var row = body.Document.Blocks.OfType<Paragraph>().ElementAt(index);
            var anchor = index == 6 ? row.ContentStart : row.ContentEnd;
            body.Selection.Select(anchor, index is 7 or 10 ? row.ContentStart : anchor);
            Console.WriteLine($"WORD_FIELD_COPY {index}");
            await AwaitWordTabGestureAsync("copied");
            if (body.Selection.Text != document.Paragraphs[index].Text || session.Snapshot.Revision != snapshot.Revision)
                throw new InvalidOperationException($"Copying row {index} changed its logical text or document revision.");
        }
        Console.WriteLine("WORD_FIELD_CLIPBOARD_OK");
    }

    private async Task VerifyWordPageFieldCaretAsync(WordEditor editor, DocumentSession session)
    {
        InvokeButton(editor, "页面视图");
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        UpdateLayout();
        var view = WordTypographyPart<WordPageView>(editor, "PART_PageView");
        var snapshot = session.Snapshot;
        var rows = ((TextDocument)snapshot.Document).Paragraphs;
        var row = rows[8];
        Jalium.UI.Controls.Image? image = null;
        for (int attempt = 0; attempt < 200; attempt++)
        {
            image = view.Template?.FindName("PART_PageImage", view) as Jalium.UI.Controls.Image;
            if (image is { IsVisible: true, Source: not null, ActualWidth: > 0, ActualHeight: > 0 }) break;
            await Task.Delay(50);
        }
        if (image is not { IsVisible: true, Source: not null, ActualWidth: > 0, ActualHeight: > 0 } ||
            view.GetPreparedPreview(snapshot) is not { } preview)
            throw new InvalidOperationException("The Word page did not render the active document.");
        InvokeButton(view, "编辑页面");
        var layout = (await preview.RenderPageAsync(view.CurrentPageNumber, view.DisplayedZoom)).TextLayout;
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        UpdateLayout();

        // Click the visual left half of س in Tax\tسعر. Its trailing edge precedes ع in source order.
        var box = layout.GetSelectionBounds(new(row.Id, 4), new(row.Id, 5)).Single();
        var target = image.TranslatePoint(new((box.X + box.Width * .25) * image.ActualWidth / layout.Bounds.Width,
            (box.Y + box.Height * .5) * image.ActualHeight / layout.Bounds.Height), this);
        Console.WriteLine(FormattableString.Invariant($"WORD_FIELD_CARET {Math.Round(target.X * DpiScale):F0} {Math.Round(target.Y * DpiScale):F0}"));
        await AwaitWordTabGestureAsync("caret");
        CheckSelection(5, 5);
        Console.WriteLine("WORD_FIELD_SELECT");
        await AwaitWordTabGestureAsync("selected");
        CheckSelection(5, 6);
        Console.WriteLine("WORD_FIELD_RETURN");
        await AwaitWordTabGestureAsync("returned");
        CheckSelection(5, 5);
        Console.WriteLine("WORD_FIELD_COLLAPSE_LEFT");
        await AwaitWordTabGestureAsync("left");
        CheckSelection(6, 6);
        Console.WriteLine("WORD_FIELD_COLLAPSE_RIGHT");
        await AwaitWordTabGestureAsync("right");
        CheckSelection(5, 5);
        Console.WriteLine("WORD_FIELD_CARET_OK");

        // The first and last visual positions in "ABC שלום 12" are not
        // offsets 0 and Length, because both edge runs are left-to-right.
        foreach (var (gesture, index, offset) in new[] { ("enter", 9, 3), ("end", 9, 9),
            ("home", 9, 3), ("next", 10, 0), ("back", 9, 9) })
        {
            Console.WriteLine($"WORD_DIRECTION_CARET {gesture}");
            await AwaitWordTabGestureAsync(gesture);
            CheckSelection(offset, offset, index);
        }
        Console.WriteLine("WORD_DIRECTION_SELECT");
        await AwaitWordTabGestureAsync("digit");
        CheckSelection(9, 10, 9);
        Console.WriteLine("WORD_DIRECTION_CARET_OK");

        var source = image.Source;
        var retained = preview.GetCacheStatistics();
        if (retained.Pages.Hits == 0 || retained.Textures.Hits == 0 || retained.EstimatedRetainedBytes <= 0)
            throw new InvalidOperationException($"The page did not reuse the on-screen preview. {retained}");
        await ClickCache("Toggle");
        var panel = view.Template?.FindName("PART_PreviewCachePanel", view) as Border;
        var total = view.Template?.FindName("PART_PreviewCacheTotal", view) as TextBlock;
        if (panel is not { IsVisible: true } || total is not { IsVisible: true, Text.Length: > 0 } || total.Text == "0 B")
            throw new InvalidOperationException("The preview cache panel did not show its memory estimate.");
        foreach (var label in new[] { "页面布局", "预览位图", "字形" })
            if (FindVisibleWordPart<TextBlock>(panel, part => part.Text == label) is null)
                throw new InvalidOperationException($"The preview cache panel is missing {label}.");
        await ClickCache("Save");
        var reduced = preview.GetCacheStatistics();
        if (reduced.Pages.Budget.MaximumEntries != 1 || reduced.Textures.Budget.Enabled ||
            reduced.Textures.EstimatedRetainedBytes != 0 || reduced.EstimatedRetainedBytes >= retained.EstimatedRetainedBytes)
            throw new InvalidOperationException($"The memory saver did not release page textures. {reduced}");
        await ClickCache("Clear");
        if (preview.GetCacheStatistics().EstimatedRetainedBytes != 0 || total.Text != "0 B" ||
            view.Template?.FindName("PART_PreviewCacheClear", view) is not WorkButton { IsEnabled: false })
            throw new InvalidOperationException("The panel did not reflect an empty cache.");
        await ClickCache("Standard");
        Console.WriteLine("WORD_CACHE_ESCAPE");
        await AwaitWordTabGestureAsync("cache-close");
        UpdateLayout();
        CheckSelection(9, 10, 9);
        if (panel.IsVisible || !ReferenceEquals(source, image.Source) || !preview.GetCacheStatistics().Textures.Budget.Enabled)
            throw new InvalidOperationException("Closing the cache panel lost the original page or the chosen policy.");
        Console.WriteLine($"WORD_PREVIEW_CACHE_OK initial={retained.EstimatedRetainedBytes} saver={reduced.EstimatedRetainedBytes} cleared=0");
        await VerifyDecodedImageCacheAsync(preview);

        async Task ClickCache(string name)
        {
            if (view.Template?.FindName("PART_PreviewCache" + name, view) is not WorkButton { IsVisible: true, IsEnabled: true } button)
                throw new InvalidOperationException($"Cannot activate the preview cache button {name}.");
            Console.WriteLine($"WORD_CACHE_BUTTON {name} {WordTabPoint(button)}");
            await AwaitWordTabGestureAsync("cache-" + name);
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();
        }

        void CheckSelection(int start, int end, int index = 8)
        {
            var actual = view.TextSelection(snapshot);
            var expected = rows[index];
            if (actual is not { } range || range.Start != new TextRangePoint(expected.Id, start) ||
                range.End != new TextRangePoint(expected.Id, end) || range.Focus != range.End ||
                session.Snapshot.Revision != snapshot.Revision)
                throw new InvalidOperationException($"Expected an unchanged row {index} with selection {start}..{end}, got {actual}.");
        }

        static void InvokeButton(DependencyObject root, string name)
        {
            var button = FindVisibleWordPart<WorkButton>(root, b => b.AccessibleName == name);
            if (button is not { IsEnabled: true, Command: { } command } || !command.CanExecute(button.CommandParameter))
                throw new InvalidOperationException($"The Word page command {name} is unavailable.");
            command.Execute(button.CommandParameter);
        }
    }

    private static async Task VerifyDecodedImageCacheAsync(WordPagePreview preview)
    {
        var assets = new List<RasterAsset>();
        foreach (int side in new[] { 32, 48, 64 })
        {
            using var stream = new MemoryStream();
            await preview.RenderPagePngAsync(stream, new(Dpi: 72, Clip: new LogicalBounds(70, 70, side, side)));
            assets.Add(RasterAsset.Read(stream.ToArray()));
        }
        using var images = new RasterImageStore();
        images.Update(assets.ToDictionary(item => item.Id));
        images.Configure(new(2, 1L << 20));
        var first = images.Get(assets[0].Id) ?? throw new InvalidOperationException("Failed to decode the small image.");
        var pixels = first.RawPixelData?.ToArray() ?? throw new InvalidOperationException("Missing decoded image pixels.");
        if (images.Get(assets[1].Id) is null || !ReferenceEquals(images.Get(assets[0].Id), first) ||
            images.Get(assets[2].Id) is null || !ReferenceEquals(images.Get(assets[0].Id), first) ||
            images.Statistics is not { Hits: 2, EntryLimitEvictions: 1, RetainedEntries: 2 })
            throw new InvalidOperationException($"The most recently used picture was not retained. {images.Statistics}");
        images.Update(new Dictionary<Guid, RasterAsset> { [assets[0].Id] = assets[0] });
        if (images.Statistics.ContentInvalidations != 1) throw new InvalidOperationException("A removed picture was retained.");
        images.Configure(new(2, 1));
        var tiny = images.Get(assets[0].Id);
        if (images.Statistics is not { RetainedEntries: 0, ByteLimitEvictions: 1, OversizedEntries: 1 } ||
            tiny?.RawPixelData is not { } decoded || !pixels.AsSpan().SequenceEqual(decoded))
            throw new InvalidOperationException($"Re-decoding the uncached picture changed its pixels. {images.Statistics}");
        tiny.Dispose();
        Console.WriteLine($"WORKS_IMAGE_CACHE_OK peak={images.Statistics.PeakRetainedBytes} retained={images.Statistics.EstimatedRetainedBytes}");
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

    private static WordParagraphRulerTabThumb? FindWordTabMarker(DependencyObject visual) =>
        FindVisibleWordPart<WordParagraphRulerTabThumb>(visual, static _ => true);

    private static T? FindVisibleWordPart<T>(DependencyObject visual, Func<T, bool> matches) where T : FrameworkElement
    {
        if (visual is T { IsVisible: true } part && matches(part)) return part;
        int count = VisualTreeHelper.GetChildrenCount(visual);
        for (int index = 0; index < count; index++)
            if (VisualTreeHelper.GetChild(visual, index) is { } child && FindVisibleWordPart(child, matches) is { } match)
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
        if (paragraphs.Length != 11 || paragraphs[2].Element(word + "pPr")?.Element(word + "tabs") is not null ||
            (string?)paragraphs[9].Element(word + "pPr")?.Element(word + "bidi")?.Attribute(word + "val") != "1" ||
            (string?)paragraphs[9].Element(word + "pPr")?.Element(word + "jc")?.Attribute(word + "val") != "start" ||
            paragraphs[10].Element(word + "pPr")?.Element(word + "bidi") is null ||
            paragraphs.Skip(3).Take(5).Any(paragraph => paragraph.Elements(word + "r").Elements(word + "tab").Count() != 2) ||
            paragraphs[8].Elements(word + "r").Elements(word + "tab").Count() != 1)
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
