#if WORKS_VERIFY_WORD_TYPOGRAPHY
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Input;
using Jalium.UI.Threading;
using Jalium.Works.Engine;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private static readonly string[] WordTypographyFixtureText = ["Corpus Word report", "Quarterly orders were confirmed."];

    private async Task VerifyWordTypographyAsync()
    {
        int exitCode = 1;
        try
        {
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            if (_model.ActiveTab is not { Editor: WordEditor editor } tab ||
                tab.Session.Snapshot is not { Document: TextDocument original } initial ||
                Environment.GetEnvironmentVariable("JALIUM_WORKS_DATA") is not { Length: > 0 } profile)
                throw new InvalidOperationException("The Word typography fixture was not opened in its workspace.");
            string path = Path.Combine(Path.GetFullPath(profile), "word-typography.docx");
            if (tab.Session.Path != path || !original.Paragraphs.Select(paragraph => paragraph.Text).SequenceEqual(WordTypographyFixtureText) ||
                original.Paragraphs.Any(paragraph => paragraph.Typography is not null) || original.PunctuationCompression is not null)
                throw new InvalidOperationException("Expected a fresh copy of the two-paragraph Word typography fixture.");

            UpdateLayout();
            var body = WordTypographyPart<RichTextBox>(editor, "PART_Text");
            var visualParagraph = body.Document.Blocks.OfType<Paragraph>().First();
            body.CaretPosition = visualParagraph.ContentStart;
            body.Selection.Select(visualParagraph.ContentStart, visualParagraph.ContentStart);
            ExecuteWordTypographyCommand(editor, "PART_ParagraphFormat");
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();
            ExecuteWordTypographyCommand(editor, "PART_ParagraphEastAsianTab");
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            UpdateLayout();

            var latin = WordTypographyPart<ComboBox>(editor, "PART_EastAsianLatinSpacing");
            var compression = WordTypographyPart<ComboBox>(editor, "PART_EastAsianPunctuationCompression");
            if (latin.SelectedIndex != 1 || compression.SelectedIndex != 0)
                throw new InvalidOperationException($"Unexpected typography defaults. Latin: {latin.SelectedIndex}. Compression: {compression.SelectedIndex}.");
            latin.SelectedIndex = 3;
            compression.SelectedIndex = 2;
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
            if (tab.Session.Snapshot.Revision != initial.Revision)
                throw new InvalidOperationException("Changing a typography draft changed the document before Apply.");
            ExecuteWordTypographyCommand(editor, "PART_ApplyParagraphFormat");

            var updated = tab.Session.Snapshot;
            if (updated.Revision != initial.Revision + 1 || updated.Document is not TextDocument text ||
                text.PunctuationCompression != TextPunctuationCompression.Punctuation ||
                !text.Paragraphs.Select(item => item.Text).SequenceEqual(WordTypographyFixtureText) ||
                text.Paragraphs[0].Typography is not { SpaceLatin: false, UseKinsoku: null, SpaceDigits: null } ||
                text.Paragraphs[1].Typography is not null)
                throw new InvalidOperationException("Apply did not commit the selected paragraph and whole-document typography in one revision.");

            var save = DocumentStore.PreflightSave(tab.Session, path);
            if (save is not { IsOriginal: true, State: SavePreflightState.Ready or SavePreflightState.PreservesSource })
                throw new InvalidOperationException($"The typography fixture cannot be saved in place: {save.State} {save.Code} {save.Message}");
            if (!await _model.SaveAsync(tab, saveAs: false) || tab.Session.IsDirty)
                throw new InvalidOperationException("The Word typography fixture did not save in place.");
            VerifyWordTypographyXml(path);
            Console.WriteLine("WORKS_WORD_TYPOGRAPHY_DESKTOP_OK");
            await VerifyWordEmphasisAsync(tab, editor);
            Console.WriteLine("WORKS_WORD_PHONETIC_GUIDE_DESKTOP_OK");
            exitCode = 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Word typography desktop verification failed: {error}");
        }
        Application.Current!.Shutdown(exitCode);
    }

    private async Task VerifyWordEmphasisAsync(DocumentTab tab, WordEditor editor)
    {
        var heading = new TextParagraph(Guid.NewGuid(), [new("季度经营复盘", new TextFormat(PointSize: 26, Color: "#194F43", Bold: true))]);
        var detail = new TextParagraph(Guid.NewGuid(), [new("客户留存　项目交付　预算执行", new TextFormat(PointSize: 19, Color: "#293D52"))]);
        tab.Session.Execute(new ReplaceParagraphs([heading, detail]));
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        UpdateLayout();
        ExecuteWordTypographyCommand(editor, "PART_OpenPageView");
        await Until(() => Part<WordPageView>(editor, "PART_PageView") is { IsVisible: true } view &&
            Part<WorkButton>(view, "PART_TogglePageEditing") is { IsVisible: true, IsEnabled: true }, "open the editable page");
        var page = WordTypographyPart<WordPageView>(editor, "PART_PageView");
        Part<WorkButton>(page, "PART_TogglePageEditing")!.PerformClick();
        await Until(() => page.ChartPastePosition?.ParagraphId == heading.Id &&
            Part<WorkButton>(page, "PART_CharacterToggle") is { IsVisible: true, IsEnabled: true }, "start editing the first paragraph");
        Part<WorkButton>(page, "PART_CharacterToggle")!.PerformClick();
        var input = Part<TextBox>(page, "PART_PageTextInput")!;
        var marks = Enum.GetValues<TextEmphasisMark>().ToDictionary(mark => mark, mark =>
            Part<WorkButton>(page, $"PART_Emphasis{mark}") ?? throw new InvalidOperationException($"Missing emphasis control for {mark}."));
        await Until(() => Ready() && marks[TextEmphasisMark.None].IsCurrent, "open all emphasis choices");

        Width = 1010;
        Height = 676;
        await Until(() => ActualWidth <= 1030 && Ready(), "lay out the compact character toolbar");
        await SelectStoryAsync();
        await ApplyAsync(TextEmphasisMark.UnderDot);
        await SendVerificationKeysAsync("Right");
        await Until(() => Ready() && marks[TextEmphasisMark.UnderDot].IsCurrent &&
            page.CurrentTextSelection(tab.Session.Snapshot) is null, "collapse the emphasized selection");

        Width = 1392;
        Height = 920;
        await Until(() => ActualWidth >= 1360 && Ready(), "lay out the full character toolbar");
        await SelectStoryAsync();
        await ApplyAsync(TextEmphasisMark.Circle);
        await ApplyAsync(TextEmphasisMark.Dot);
        await ApplyAsync(TextEmphasisMark.Comma);
        await ApplyAsync(TextEmphasisMark.None);
        await SendVerificationKeysAsync("ctrl+z");
        await Until(() => HasMark(TextEmphasisMark.Comma) && Ready(), "undo clearing the emphasis");
        await SendVerificationKeysAsync("ctrl+y");
        await Until(() => HasMark(TextEmphasisMark.None) && Ready(), "redo clearing the emphasis");
        Console.WriteLine("WORKS_WORD_EMPHASIS_DESKTOP_OK");
        await VerifyGuidesAsync();
        await VerifyInkAsync();

        async Task VerifyInkAsync()
        {
            var open = Part<WorkButton>(page, "PART_InkToggle")!;
            await Until(() => open.IsVisible && open.IsEnabled, "enable the ink tools");
            open.PerformClick();
            var target = Part<Border>(page, "PART_InkTarget")!;
            var done = Part<WorkButton>(page, "PART_InkDone")!;
            await Until(() => done.IsVisible && target is { IsVisible: true, ActualWidth: > 200, ActualHeight: > 200 },
                "lay out the ink layer");
            var revision = tab.Session.Snapshot.Revision;
            Send(UIElement.PreviewPointerDownEvent, 80, .25f);
            Send(UIElement.PreviewPointerMoveEvent, 122, .75f);
            Send(UIElement.PreviewPointerUpEvent, 166, .5f);
            await Until(() => tab.Session.Snapshot.Revision == revision + 1 &&
                tab.Session.Snapshot.Document is TextDocument { Figures: [{ Root.Ink.Points: [_, { Pressure: .75f, TiltX: 14 }, _] }] } &&
                page.GetPreparedPreview(tab.Session.Snapshot) is not null, "record the pressure and tilt in one ink stroke");
            var choose = Part<WorkButton>(page, "PART_InkSelect")!;
            choose.PerformClick();
            await Until(() => choose.IsCurrent && Part<WorkButton>(page, "PART_InkSelectAll") is { IsEnabled: true },
                "enable selection after repagination");
            Part<WorkButton>(page, "PART_InkSelectAll")!.PerformClick();
            var field = Part<TextBox>(page, "PART_InkText")!;
            var insert = Part<WorkButton>(page, "PART_InkInsert")!;
            await Until(() => field.IsVisible && !insert.IsEnabled, "open the ink transcription draft");
            field.Text = "确认";
            await Until(() => insert.IsEnabled, "review ink transcription");
            insert.PerformClick();
            await Until(() => tab.Session.Snapshot.Document is TextDocument { Figures.Length: 1 } after &&
                after.Paragraphs[0].Text.EndsWith("确认", StringComparison.Ordinal), "insert text without replacing ink");
            tab.Session.Undo();
            await Until(() => tab.Session.Snapshot.Document is TextDocument { Figures.Length: 1 } restored &&
                restored.Paragraphs[0].Text == "重庆", "undo only the ink transcription");
            done.PerformClick();
            Console.WriteLine("WORKS_WORD_INK_DESKTOP_OK");

            void Send(RoutedEvent routed, double x, float pressure)
            {
                var point = new PointerPoint(101, target.TranslatePoint(new Point(x, 154), this), PointerDeviceType.Pen,
                    routed != UIElement.PreviewPointerUpEvent, new PointerPointProperties { Pressure = pressure, XTilt = 14 }, 0, 0);
                var e = new PointerEventArgs(point, ModifierKeys.None, 0) { RoutedEvent = routed };
                target.RaiseEvent(e);
                if (!e.Handled) throw new InvalidOperationException("The generated pen input did not reach the Word page.");
            }
        }

        async Task VerifyGuidesAsync()
        {
            var city = new TextParagraph(Guid.NewGuid(), [new("重庆", new TextFormat(PointSize: 27, Color: "#164E41", Bold: true))]);
            var invitation = new TextParagraph(Guid.NewGuid(), [new("沿着长江，走进山城。", new TextFormat(PointSize: 20, Color: "#243D49"))])
                { PhoneticGuides = [new(2, 2, "cháng jiāng", PointSize: 9)] };
            var station = new TextParagraph(Guid.NewGuid(), [new("東京駅から京都へ", new TextFormat(PointSize: 18, Color: "#354D65"))])
                { PhoneticGuides = [new(0, 3, "とうきょうえき", "ja-JP", 8), new(5, 2, "きょうと", "ja-JP", 8)] };
            tab.Session.Execute(new ReplaceParagraphs([city, invitation, station]));
            var open = Part<WorkButton>(page, "PART_GuideOpen")!;
            await Until(() => page.ChartPastePosition == new TextRangePoint(city.Id, 0) && Ready() && open.IsVisible,
                "load a Word paragraph with neighboring Chinese and Japanese readings");
            await SendVerificationKeysAsync("shift+End");
            await Until(() => page.CurrentTextSelection(tab.Session.Snapshot)?.Ranges is [var range] &&
                range.Start == new TextRangePoint(city.Id, 0) && range.End == new TextRangePoint(city.Id, city.Text.Length),
                "select the city using the keyboard");
            var revision = tab.Session.Snapshot.Revision;
            open.PerformClick();
            var reading = Part<TextBox>(page, "PART_GuideReading")!;
            var size = Part<TextBox>(page, "PART_GuideSize")!;
            var apply = Part<WorkButton>(page, "PART_GuideApply")!;
            var clear = Part<WorkButton>(page, "PART_GuideClear")!;
            var alignment = Part<ComboBox>(page, "PART_GuideAlignment")!;
            var language = Part<ComboBox>(page, "PART_GuideLanguage")!;
            await Until(() => reading.IsKeyboardFocused && !apply.IsEnabled && !clear.IsVisible &&
                Part<TextBlock>(page, "PART_GuideBasis")?.Text == city.Text, "focus the empty pronunciation field");
            reading.Text = "chóng qìng";
            size.Text = "12.3";
            await Until(() => apply.IsEnabled && Part<TextBlock>(page, "PART_GuidePreview")?.Text == reading.Text, "preview the reading");
            await SendVerificationKeysAsync("Return");
            await Until(() => Part<TextBlock>(page, "PART_GuideHint") is { IsVisible: true, Text.Length: > 0 } &&
                size.IsKeyboardFocused && tab.Session.Snapshot.Revision == revision, "focus the invalid size without editing");
            await SendVerificationKeysAsync("1");
            await SendVerificationKeysAsync("2");
            await Until(() => size.Text == "12", "replace the selected invalid size with the keyboard");
            alignment.SelectedIndex = 4;
            await Until(() => alignment.SelectedIndex == 4 && language.SelectedIndex == 0 &&
                Part<TextBlock>(page, "PART_GuideHint")?.IsVisible == false, "correct the draft reading");
            await SendVerificationKeysAsync("Return");
            await Until(() => Ready() && tab.Session.Snapshot.Revision == revision + 1 && HasReading(), "commit one reading with Enter");
            await SendVerificationKeysAsync("Right");
            await Until(() => page.CurrentTextSelection(tab.Session.Snapshot) is null, "place the caret after the reading");
            Width = 1010;
            Height = 676;
            await Until(() => ActualWidth <= 1030 && Ready(), "inspect the compact pronunciation toolbar");
            open.PerformClick();
            await Until(() => reading.IsKeyboardFocused && clear.IsVisible && reading.Text == "chóng qìng" &&
                alignment.SelectedIndex == 4 && size.Text == "12", "load the existing phonetic guide from the caret");
            reading.Text = "另一个读音";
            await SendVerificationKeysAsync("Escape");
            await Until(() => Ready() && !reading.IsVisible && HasReading() && tab.Session.Snapshot.Revision == revision + 1,
                "cancel a draft reading without modifying the document");
            open.PerformClick();
            await Until(() => reading.IsKeyboardFocused && reading.Text == "chóng qìng", "restore the saved reading");
            clear.PerformClick();
            await Until(() => Ready() && tab.Session.Snapshot.Revision == revision + 2 &&
                tab.Session.Snapshot.Document is TextDocument current && current.Paragraphs[0].PhoneticGuides.IsEmpty &&
                current.Paragraphs[0].Text == city.Text && current.Paragraphs[1].PhoneticGuides.Length == 1, "remove only one guide");
            await SendVerificationKeysAsync("ctrl+z");
            await Until(() => Ready() && HasReading(), "restore a cleared reading with undo");

            bool HasReading() => tab.Session.Snapshot.Document is TextDocument current &&
                current.Paragraphs[0].Text == city.Text && current.Paragraphs[0].PhoneticGuides is
                    [{ Start: 0, Length: 2, Reading: "chóng qìng", PointSize: 12, Alignment: TextPhoneticAlignment.DistributeSpace }] &&
                current.Paragraphs[2].PhoneticGuides.Length == 2;
        }

        async Task SelectStoryAsync()
        {
            await SendVerificationKeysAsync("ctrl+Home");
            await Until(() => page.ChartPastePosition == new TextRangePoint(heading.Id, 0), "go to the first character");
            await SendVerificationKeysAsync("ctrl+a");
            await Until(() => BothSelected() && page.ChartPastePosition == new TextRangePoint(detail.Id, detail.Text.Length),
                "select both paragraphs");
        }

        async Task ApplyAsync(TextEmphasisMark mark)
        {
            var revision = tab.Session.Snapshot.Revision;
            marks[mark].PerformClick();
            await Until(() => Ready() && BothSelected() && marks[mark].IsCurrent && marks.Count(pair => pair.Value.IsCurrent) == 1 &&
                tab.Session.Snapshot.Revision == revision + 1 && HasMark(mark), $"apply {mark} once and return focus to the page");
        }

        bool BothSelected() => page.CurrentTextSelection(tab.Session.Snapshot)?.Ranges is [var range] &&
            range.Start == new TextRangePoint(heading.Id, 0) && range.End == new TextRangePoint(detail.Id, detail.Text.Length);

        bool HasMark(TextEmphasisMark mark) =>
            tab.Session.Snapshot.Document is TextDocument { Paragraphs: [var first, var second] } &&
            first.Text == heading.Text && second.Text == detail.Text && first.Runs.Concat(second.Runs).All(run => run.Format.Emphasis == mark);

        bool Ready() => input.IsKeyboardFocused && marks.Values.All(button =>
            button is { IsEnabled: true, IsVisible: true, ActualWidth: >= 24, ActualHeight: >= 24 });

        static T? Part<T>(Control root, string name) where T : class => root.Template?.FindName(name, root) as T;

        static async Task Until(Func<bool> condition, string action)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!condition())
            {
                if (timeout.IsCancellationRequested) throw new TimeoutException($"Could not {action}.");
                await Task.Delay(30);
            }
            await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        }
    }

    private static T WordTypographyPart<T>(WordEditor editor, string name) where T : FrameworkElement =>
        editor.Template?.FindName(name, editor) is T { IsVisible: true, IsEnabled: true } part ? part :
            throw new InvalidOperationException($"The active Word template is missing the visible, enabled part {name}.");

    private static void ExecuteWordTypographyCommand(WordEditor editor, string name)
    {
        var button = WordTypographyPart<WorkButton>(editor, name);
        if (button.Command is not { } command || !command.CanExecute(button.CommandParameter))
            throw new InvalidOperationException($"The Word template command for {name} is unavailable.");
        command.Execute(button.CommandParameter);
    }

    private static void VerifyWordTypographyXml(string path)
    {
        XNamespace word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        using var package = ZipFile.OpenRead(path);
        var document = ReadPart("word/document.xml");
        var settings = ReadPart("word/settings.xml");
        var paragraphs = document.Element(word + "body")?.Elements(word + "p").ToArray() ?? [];
        if (!paragraphs.Select(paragraph => string.Concat(paragraph.Descendants(word + "t").Select(run => run.Value)))
                .SequenceEqual(WordTypographyFixtureText) ||
            (string?)paragraphs[0].Element(word + "pPr")?.Element(word + "autoSpaceDE")?.Attribute(word + "val") != "0" ||
            paragraphs[1].Element(word + "pPr")?.Element(word + "autoSpaceDE") is not null ||
            (string?)settings.Element(word + "characterSpacingControl")?.Attribute(word + "val") != "compressPunctuation")
            throw new InvalidDataException("The saved DOCX is missing the expected paragraph and document typography settings.");

        XElement ReadPart(string name)
        {
            var entry = package.GetEntry(name) ?? throw new InvalidDataException($"The saved DOCX is missing {name}.");
            using var stream = entry.Open();
            return XElement.Load(stream);
        }
    }
}
#endif
