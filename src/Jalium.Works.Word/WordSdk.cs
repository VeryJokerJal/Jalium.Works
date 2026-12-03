using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>Creates and opens word-processing sessions for Word documents and templates, text and JWORK.</summary>
public static partial class WordSdk
{
    public const string ThemeUri = "/Jalium.Works.Word;component/Themes/Word.jalxaml";

#if WORKS_JALIUM_UI
    /// <summary>Creates the default Word control theme for an initialized Jalium application.</summary>
    public static Jalium.UI.ResourceDictionary CreateTheme() => WorksTheme.Load(typeof(WordEditor), ThemeUri);
#endif

    public static WorksSession Create() => WorksSdk.Create(DocumentKind.Text);
    public static WorksSession FromDocument(TextDocument document) => WorksSdk.FromDocument(document);
    public static TextDocument GetDocument(WorksSession session, long? revision = null) => ProductSession.Read<TextDocument>(session, revision);

    /// <summary>Creates an independent document from the current revision of a DOTX, DOTM or legacy DOT template.</summary>
    public static WorksSession CreateFromTemplate(WorksSession template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return new WorksSession(DocumentStore.CreateWordFromTemplate(template.GetEditorSession()));
    }

    /// <summary>Opens a Word template to create an independent editable document.</summary>
    public static Task<WorksSession> CreateFromTemplateAsync(string path, CancellationToken cancellationToken = default) =>
        WorksSdk.Guard(async () => new WorksSession(DocumentStore.CreateWordFromTemplate(
            await DocumentStore.OpenAsync(path, cancellationToken).ConfigureAwait(false))), "open");

    /// <summary>Sets the first or anchored section's paper and margins in points. An anchored section inherits when page is null.</summary>
    /// <param name="binding">Optional document-wide arrangement for margins and gutters.</param>
    public static EditResult SetPageSetup(WorksSession session, PageSetup? page, Guid? afterParagraphId = null,
        TextPageBinding? binding = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.page-setup",
            [new SetTextPageSetup(page, afterParagraphId, binding)]));
    }

    public static Task<WorksSession> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenAsync(path, cancellationToken), DocumentKind.Text);

    public static Task<WorksSession> OpenAsync(Stream input, WorksOpenOptions options, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenAsync(input, options, cancellationToken), DocumentKind.Text);

    public static Task<WorksSession> OpenProtectedAsync(string path, string password, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenProtectedAsync(path, password, cancellationToken), DocumentKind.Text);

    public static Task<WorksSession> OpenProtectedAsync(Stream input, WorksOpenOptions options, string password,
        CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenProtectedAsync(input, options, password, cancellationToken), DocumentKind.Text);
}
