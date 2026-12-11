#if WORKS_VERIFY_WORD_TYPOGRAPHY
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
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
            exitCode = 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Word typography desktop verification failed: {error}");
        }
        Application.Current!.Shutdown(exitCode);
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
