using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Returns sources from the document's native bibliography store.</summary>
    public static ImmutableArray<WordBibliographySource> GetBibliographySources(WorksSession session, long? revision = null) =>
        WordBibliographyStore.Read(GetDocument(session, revision)).Sources;

    /// <summary>Reports the current style, including the original name and file reference of an external style.</summary>
    public static WordBibliographyStyleInfo GetBibliographyStyle(WorksSession session, long? revision = null) =>
        WordBibliographyStore.Read(GetDocument(session, revision)).Style;

    /// <summary>Lists native citations in body and table reading order.</summary>
    public static ImmutableArray<WordCitationInfo> GetCitations(WorksSession session, long? revision = null) =>
        [.. ParagraphsInReadingOrder(GetDocument(session, revision)).SelectMany(paragraph =>
            TextFields.Visible(paragraph.Fields).Select(field =>
                TextBibliography.IsCitation(field.Definition.Code) && TextReferenceFields.Words(field.Definition) is { } words &&
                    WordCitationCode.Parse(words) is { } citation
                    ? new WordCitationInfo(field.Id, new(paragraph.Id, field.Start), citation.Sources,
                        paragraph.Text.Substring(field.Start, field.Length), field.Definition.Locked) : null)).OfType<WordCitationInfo>()];

    /// <summary>Creates or updates a source by its native tag and refreshes affected citation and bibliography results.</summary>
    public static Task<WordFieldUpdate> SetBibliographySourceAsync(WorksSession session, WordBibliographySource source,
        CancellationToken cancellationToken = default) =>
        ApplyBibliographyAsync(session, (snapshot, token) => PrepareBibliographyStoreAsync(snapshot, store => store.Upsert(source), token), cancellationToken);

    /// <summary>Removes an unused source and refreshes the bibliography.</summary>
    public static Task<WordFieldUpdate> RemoveBibliographySourceAsync(WorksSession session, string tag,
        CancellationToken cancellationToken = default) =>
        ApplyBibliographyAsync(session, (snapshot, token) => PrepareRemoveBibliographySourceAsync(snapshot, tag, token), cancellationToken);

    /// <summary>Changes the native style and calculates the results with the selected format.</summary>
    public static Task<WordFieldUpdate> SetBibliographyStyleAsync(WorksSession session, WordBibliographyStyle style,
        CancellationToken cancellationToken = default) =>
        ApplyBibliographyAsync(session, (snapshot, token) => PrepareBibliographyStoreAsync(snapshot, store => store.SetStyle(style), token), cancellationToken);

    /// <summary>Inserts a native citation or updates the citation at the supplied position by its field identity.</summary>
    public static Task<WordFieldUpdate> SetCitationAsync(WorksSession session, TextRangePoint position, ImmutableArray<WordCitationSource> sources,
        Guid? citationId = null, CancellationToken cancellationToken = default) =>
        ApplyBibliographyAsync(session, (snapshot, token) => PrepareCitationAsync(snapshot, position, sources, citationId, token), cancellationToken);

    /// <summary>Inserts a native bibliography after a body paragraph, optionally limited to the specified source tags.</summary>
    public static Task<WordFieldUpdate> InsertBibliographyAsync(WorksSession session, Guid afterParagraphId, string title = "参考文献",
        ImmutableArray<string> tags = default, CancellationToken cancellationToken = default) =>
        ApplyBibliographyAsync(session, (snapshot, token) => PrepareBibliographyAsync(snapshot, afterParagraphId, title, tags, token), cancellationToken);

    private static async Task<WordFieldUpdate> ApplyBibliographyAsync(WorksSession session,
        Func<DocumentSnapshot, CancellationToken, Task<BibliographyEdit>> prepare, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot();
        var plan = await prepare(snapshot, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (plan.Edit is null) return new(snapshot.Revision, snapshot.Revision, 0);
        var receipt = session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.bibliography", [plan.Edit]));
        return new(snapshot.Revision, receipt.Revision, plan.Changed);
    }

    internal static Task<BibliographyEdit> PrepareRemoveBibliographySourceAsync(DocumentSnapshot snapshot, string tag, CancellationToken token)
    {
        var document = BibliographyDocument(snapshot);
        bool used = ParagraphsInReadingOrder(document).SelectMany(paragraph => TextFields.Visible(paragraph.Fields))
            .SelectMany(WordCitationCode.ReferencedTags).Contains(tag, StringComparer.OrdinalIgnoreCase);
        used |= document.FieldSpans.Select(span => span.Definition)
            .Concat(ParagraphsInReadingOrder(document).SelectMany(paragraph => paragraph.Fields.Select(field => field.Definition)))
            .Any(definition => WordFieldCode.Parse(definition)?.Bibliography?.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase) == true);
        if (used) throw new InvalidOperationException("此来源仍在引文或指定来源的文献表中使用。");
        return PrepareBibliographyStoreAsync(snapshot, store => store.Remove(tag), token);
    }

    internal static Task<BibliographyEdit> PrepareBibliographyStoreAsync(DocumentSnapshot snapshot,
        Func<WordBibliographyStore, TextCustomXmlItem> change, CancellationToken token)
    {
        var document = BibliographyDocument(snapshot);
        var store = new SetTextCustomXmlItem(change(WordBibliographyStore.Read(document)));
        var proposed = (TextDocument)store.ApplyChecked(document);
        return PrepareBibliographyFieldsAsync(snapshot with { Document = proposed }, proposed, null, token,
            ReferenceEquals(document, proposed) ? null : store);
    }

    internal static Task<BibliographyEdit> PrepareCitationAsync(DocumentSnapshot snapshot, TextRangePoint position,
        ImmutableArray<WordCitationSource> sources, Guid? citationId, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(position);
        var document = BibliographyDocument(snapshot);
        var store = WordBibliographyStore.Read(document);
        var library = store.Sources.Select(source => source.Tag).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(tag => tag, StringComparer.OrdinalIgnoreCase);
        if (store.Style.BuiltIn is null) throw new InvalidOperationException("请先选择可计算的引文样式。");
        if (sources.IsDefaultOrEmpty || sources.Any(source => source is null || source.Tag is null || !library.ContainsKey(source.Tag)))
            throw new ArgumentException("引文只能使用文档中已保存的来源。", nameof(sources));
        string code = WordCitationCode.Author([.. sources.Select(source => source with { Tag = library[source.Tag] })]);
        var paragraph = ParagraphsInReadingOrder(document).FirstOrDefault(item => item.Id == position.ParagraphId) ??
            throw new ArgumentException("找不到引文所在的段落。", nameof(position));
        int offset = position.Offset;
        if (!TextComments.ValidRange(paragraph.Text, offset, 0) || paragraph.Fields.Any(field => field.Start < offset && offset < field.Start + field.Length) ||
            (!document.FieldSpans.IsEmpty && SpanningFieldSlices(document)[paragraph.Id].Any(slice => offset >= slice.Start && offset < slice.End)))
            throw new ArgumentException("请在现有域结果和行内对象以外插入引文。", nameof(position));
        var old = citationId is null ? null : paragraph.Fields.FirstOrDefault(field => field.Id == citationId &&
            field.Start == offset && TextBibliography.IsCitation(field.Definition.Code));
        if (citationId is not null && old is null) throw new ArgumentException("指定的引文已移动或不存在。", nameof(citationId));
        if (old?.Definition.Locked == true) throw new InvalidOperationException("引文已锁定。");
        var definition = new TextFieldDefinition(code, Dirty: true);
        var field = old is null ? new TextField(Guid.NewGuid(), offset, 0, definition) : old with { Definition = definition };
        var fields = old is null
            ? paragraph.Fields.Add(field).OrderBy(item => item.Start).ThenBy(item => item.Length).ToImmutableArray()
            : paragraph.Fields.Replace(old, field);
        var proposed = TextNavigation.RewriteParagraphs(document, item => item.Id == paragraph.Id ? item with { Fields = fields } : item);
        return PrepareBibliographyFieldsAsync(snapshot, proposed, null, token, requireCalculated: field.Id);
    }

    internal static Task<BibliographyEdit> PrepareBibliographyAsync(DocumentSnapshot snapshot, Guid afterParagraphId, string title,
        ImmutableArray<string> tags, CancellationToken token)
    {
        var document = BibliographyDocument(snapshot);
        if (!WordBibliographyStore.ValidText(title)) throw new ArgumentException("参考文献表标题无效。", nameof(title));
        string code = WordBibliographyCode.Author(tags);
        var store = WordBibliographyStore.Read(document);
        var sources = store.Sources;
        if (sources.IsEmpty || !tags.IsDefaultOrEmpty && tags.Any(tag => !sources.Any(source => source.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("请先保存参考文献表需要的来源。");
        if (store.Style.BuiltIn is null) throw new InvalidOperationException("请先选择可计算的参考文献样式。");
        int index = DocumentValidation.IndexOf(document.Paragraphs, paragraph => paragraph.Id == afterParagraphId);
        var priorPositions = document.Paragraphs.Select((paragraph, ordinal) => (paragraph.Id, ordinal))
            .ToDictionary(item => item.Id, item => item.ordinal);
        if (document.FieldSpans.Any(span => priorPositions[span.Start.ParagraphId] <= index && index < priorPositions[span.End.ParagraphId]))
            throw new InvalidOperationException("请在现有域结果之外插入参考文献表。");
        var start = TextParagraph.Create() with { Layout = new(LeftIndent: 36, FirstLineIndent: -36, SpaceAfter: 6) };
        var end = TextParagraph.Create();
        var field = new TextFieldSpan(Guid.NewGuid(), new(start.Id, 0), new(end.Id, 0), new(code, Dirty: true));
        ImmutableArray<TextParagraph> inserted = string.IsNullOrWhiteSpace(title) ? [start, end] : [TextParagraph.Create(title, ParagraphRole.Heading), start, end];
        var projected = document with
        {
            Paragraphs = document.Paragraphs.InsertRange(index + 1, inserted),
            FieldSpans = document.FieldSpans.Insert(document.FieldSpans.Count(span => priorPositions[span.Start.ParagraphId] <= index), field)
        };
        return PrepareBibliographyFieldsAsync(snapshot, projected, inserted[0].Id, token, requireCalculated: field.Id);
    }

    private static async Task<BibliographyEdit> PrepareBibliographyFieldsAsync(DocumentSnapshot source, TextDocument proposed, Guid? focus,
        CancellationToken token, DocumentEdit? store = null, Guid? requireCalculated = null)
    {
        var result = await RecalculateFieldsAsync(source with { Document = proposed }, DateTimeOffset.Now, token, bibliographyOnly: true)
            .ConfigureAwait(false);
        if (requireCalculated is { } id && (result.Document.FieldSpans.Any(span => span.Id == id && span.Definition.Dirty) ||
            ParagraphsInReadingOrder(result.Document).Any(paragraph => paragraph.Fields.Any(field => field.Id == id && field.Definition.Dirty))))
            throw new InvalidOperationException("当前样式无法计算此来源的结果。");

        DocumentEdit? edit = ReferenceEquals(result.Document, source.Document) ? null :
            new ReplaceParagraphs(result.Document.Paragraphs, result.Document.Tables, UseSuppliedPictures: true, UseSuppliedFields: true,
                UseSuppliedNavigation: true) { FieldSpans = result.Document.FieldSpans };
        return new(store is null ? edit : edit is null ? store : new EditBatch([store, edit]), focus, result.ChangedFields);
    }

    private static TextDocument BibliographyDocument(DocumentSnapshot snapshot)
    {
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("文献引用仅适用于文字文档。", nameof(snapshot));
        if (document.TrackTextRevisions) throw new InvalidOperationException("请先关闭修订记录，再编辑文献引用。");
        return document;
    }

    internal sealed record BibliographyEdit(DocumentEdit? Edit, Guid? Focus, int Changed);
}
