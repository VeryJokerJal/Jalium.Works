#if WORKS_VERIFY_EDITOR_LIFETIME
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Data;
using Jalium.UI.Threading;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Pdf;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task VerifySdkEditorLifetimeAsync()
    {
        int exitCode = 1;
        var workspace = Content;
        try
        {
            await VerifyWordBindingAsync();
            await VerifyClosedViewerAsync(new ExcelEditor(), ExcelSdk.Create(),
                editor => LifetimePart<CellGrid>(editor, "PART_Grid")?.Sheet is not null);
            await VerifyClosedViewerAsync(new PowerPointEditor(), PowerPointSdk.Create(),
                editor => LifetimePart<SlideStage>(editor, "PART_Stage") is { } stage &&
                    LifetimePart<SlideArtwork>(stage, "PART_SlideArtwork")?.Scene is not null);
            string profile = Environment.GetEnvironmentVariable("JALIUM_WORKS_DATA")
                ?? throw new InvalidOperationException("Missing isolated workspace profile.");
            await VerifyClosedViewerAsync(new PdfReader(), await PdfSdk.OpenAsync(Path.Combine(profile, "lifetime.pdf")),
                editor => LifetimePart<Image>(editor, "PART_PdfImage")?.Source is not null);
            Console.WriteLine("WORKS_SDK_EDITOR_LIFETIME_DESKTOP_OK");
            exitCode = 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"SDK editor lifetime verification failed: {error}");
        }
        finally
        {
            Content = workspace;
        }
        Application.Current!.Shutdown(exitCode);
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(LifetimeHost))]
    private async Task VerifyWordBindingAsync()
    {
        await using var first = WordSession("First session");
        await using var second = WordSession("Second session");
        await using var third = WordSession("Third session");
        using var observer = new LifetimeObserver();

        // Keep the UI dispatcher from draining the old change until after A -> B -> A.
        observer.SdkSession = first;
        Task.Run(() =>
        {
            var snapshot = first.GetSnapshot();
            first.ApplyCommands(new ApplyRequest(first.DocumentId, snapshot.Revision, Guid.NewGuid(), "verification",
                [new ReplaceParagraphs([TextParagraph.Create("Updated first session")])]));
        }).GetAwaiter().GetResult();
        observer.SdkSession = second;
        observer.SdkSession = first;
        int attachedRefreshes = observer.Refreshes;
        await LifetimeIdleAsync();
        if (observer.Refreshes != attachedRefreshes || observer.ShownRevision != first.GetSnapshot().Revision)
            throw new InvalidOperationException("An old queued revision refreshed a later binding to the same session.");

        using var editor = new WordEditor();
        var host = new LifetimeHost { Current = first };
        var expression = BindingOperations.SetBinding(editor, DocumentPane.SdkSessionProperty,
            new Binding(nameof(LifetimeHost.Current)) { Source = host, Mode = BindingMode.TwoWay });
        Content = editor;
        await LifetimeIdleAsync();
        if (!DisplaysWord(editor, "Updated first session"))
            throw new InvalidOperationException("The Word template did not display the bound SDK document.");
        var bold = editor.GetEditorCommands().Single(item => item.Id == "word.bold");
        var text = LifetimePart<RichTextBox>(editor, "PART_Text")!;
        long beforeFormat = first.GetSnapshot().Revision;
        text.Focus();
        text.Selection.Select(text.Document.ContentStart, text.Document.ContentEnd);
        if (!bold.TryExecute() || !WordSdk.GetDocument(first).Paragraphs[0].Runs.Any(run => run.Format.Bold) ||
            !first.Undo() || WordSdk.GetDocument(first).Paragraphs[0].Runs.Any(run => run.Format.Bold))
            throw new InvalidOperationException("The SDK command did not format and undo the selected text.");
        await LifetimeIdleAsync();

        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        await using (var events = first.SubscribeChanges(beforeFormat, deadline.Token).GetAsyncEnumerator())
        {
            if (!await events.MoveNextAsync() || events.Current.Origin == "Host" || events.Current.Targets.IsEmpty ||
                !await events.MoveNextAsync() || events.Current.Origin != "Undo")
                throw new InvalidOperationException("The Word command and its undo did not reach the SDK event stream.");
            var objects = first.GetObjects();
            var paragraph = objects.Read(WorksObjectKind.Paragraph).Items[0];
            var plan = first.PrepareObjects(objects, [WorksObjectEdit.ReplaceRange(paragraph, 0, 7, "Reviewed")], Guid.NewGuid(), "host");
            if (!first.ApplyObjects(plan).Changed || !await events.MoveNextAsync() || events.Current.Origin != "Objects" ||
                !events.Current.Targets.Contains(paragraph.Key.Id))
                throw new InvalidOperationException("An SDK paragraph edit missed the common event stream.");
            await LifetimeIdleAsync();
            if (!DisplaysWord(editor, "Reviewed first session") || !first.Undo())
                throw new InvalidOperationException("The bound Word editor did not adopt the SDK change.");
            await LifetimeIdleAsync();
            if (!DisplaysWord(editor, "Updated first session")) throw new InvalidOperationException("Undo did not restore the bound editor.");
        }
        Console.WriteLine("WORKS_OBJECT_EDITOR_EVENTS_OK");

        // The old close callback is queued while the host attaches a replacement.
        Task.Run(() => first.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        host.Current = second;
        await LifetimeIdleAsync();
        if (observer.Session is not null || !ReferenceEquals(editor.SdkSession, second) || !DisplaysWord(editor, "Second session"))
            throw new InvalidOperationException("Closing the old session affected the replacement or left another editor attached.");
        if (bold.CanExecute || bold.TryExecute() || second.GetSnapshot().Revision != 0)
            throw new InvalidOperationException("An old format command was redirected to a new session.");
        Console.WriteLine("WORKS_EDITOR_COMMAND_SDK_OK");

        var previousEngine = second.GetEditorSession();
        var previousSnapshot = previousEngine.Snapshot;
        await Task.Run(() => second.DisposeAsync().AsTask());
        await LifetimeIdleAsync();
        if (editor.Session is not null || editor.SdkSession is not null ||
            !ReferenceEquals(host.Current, second) ||
            !ReferenceEquals(BindingOperations.GetBindingExpression(editor, DocumentPane.SdkSessionProperty), expression) ||
            LifetimePart<RichTextBox>(editor, "PART_Text") is not { IsReadOnly: true } empty ||
            !string.IsNullOrWhiteSpace(empty.Document.GetText()))
            throw new InvalidOperationException("The closed Word session retained its view or changed the host's binding.");

        try
        {
            previousEngine.Execute(new ReplaceParagraphs([TextParagraph.Create("Late edit")]));
            throw new IOException("The closed engine accepted an edit through an old editor reference.");
        }
        catch (InvalidOperationException) when (ReferenceEquals(previousEngine.Snapshot, previousSnapshot)) { }

        host.Current = third;
        await LifetimeIdleAsync();
        if (!ReferenceEquals(editor.SdkSession, third) || !DisplaysWord(editor, "Third session"))
            throw new InvalidOperationException("The same Word template did not accept a new session through its original binding.");

        observer.Dispose();
        observer.SdkSession = third;
        await LifetimeIdleAsync();
        if (observer.Session is not null || observer.SdkSession is not null)
            throw new InvalidOperationException("A disposed document pane attached to another session.");
    }

    private async Task VerifyClosedViewerAsync<T>(T editor, WorksSession session, Func<T, bool> displaysDocument)
        where T : DocumentPane
    {
        using (editor)
        {
            await using (session)
            {
                editor.SdkSession = session;
                Content = editor;
                var wait = Stopwatch.StartNew();
                do
                {
                    await LifetimeIdleAsync();
                    if (displaysDocument(editor)) break;
                    await Task.Delay(40);
                }
                while (wait.Elapsed < TimeSpan.FromSeconds(16));
                if (!displaysDocument(editor))
                    throw new InvalidOperationException($"The {session.Kind} editor did not render its SDK document.");
                var commands = editor.GetEditorCommands();
                if (commands.Count == 0 || !commands.Any(command => command.CanExecute) ||
                    commands.DistinctBy(command => command.Id).Count() != commands.Count)
                    throw new InvalidOperationException($"The {session.Kind} command catalog is empty or ambiguous.");

                await Task.Run(() => session.DisposeAsync().AsTask());
                await LifetimeIdleAsync();
                if (commands.Any(command => command.CanExecute || command.TryExecute()) || editor.GetEditorCommands().Count != 0)
                    throw new InvalidOperationException("An editor command survived its document binding.");
                if (editor.Session is not null || editor.SdkSession is not null || displaysDocument(editor))
                    throw new InvalidOperationException($"The {session.Kind} editor retained its closed SDK document.");
            }
        }
    }

    private async Task LifetimeIdleAsync()
    {
        await Jalium.UI.Threading.Dispatcher.Yield(DispatcherPriority.ContextIdle);
        UpdateLayout();
    }

    private static T? LifetimePart<T>(Control control, string name) where T : FrameworkElement =>
        control.Template?.FindName(name, control) as T;

    private static bool DisplaysWord(WordEditor editor, string text) =>
        LifetimePart<RichTextBox>(editor, "PART_Text")?.Document.GetText().Contains(text, StringComparison.Ordinal) == true;

    private static WorksSession WordSession(string text) =>
        WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [TextParagraph.Create(text)], new()));

    private sealed class LifetimeObserver() : DocumentPane(DocumentKind.Text)
    {
        internal int Refreshes { get; private set; }
        internal long ShownRevision { get; private set; }

        public override void Find() { }

        protected override void Refresh(DocumentSnapshot snapshot)
        {
            Refreshes++;
            ShownRevision = snapshot.Revision;
        }
    }

    private sealed class LifetimeHost : INotifyPropertyChanged
    {
        private WorksSession? _current;
        public event PropertyChangedEventHandler? PropertyChanged;

        public WorksSession? Current
        {
            get => _current;
            set
            {
                if (ReferenceEquals(_current, value)) return;
                _current = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Current)));
            }
        }
    }
}
#endif
