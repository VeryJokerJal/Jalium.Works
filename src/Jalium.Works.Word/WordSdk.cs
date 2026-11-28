using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>Creates and opens word-processing sessions for DOCX, text and JWORK documents.</summary>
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

    public static Task<WorksSession> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenAsync(path, cancellationToken), DocumentKind.Text);

    public static Task<WorksSession> OpenAsync(Stream input, WorksOpenOptions options, CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.OpenAsync(input, options, cancellationToken), DocumentKind.Text);
}
