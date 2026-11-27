using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordNoteLocation(TextNote Note, string Label, int SectionNumber, int ReferencePage, int ReferencePageLabel,
    double ReferenceTop, int NotePage, int NotePageLabel, double NoteTop);

public static partial class WordSdk
{
    public static ImmutableArray<TextNoteEntry> GetNotes(WorksSession session, long? revision = null) => TextNotes.Resolve(GetDocument(session, revision));

    public static Guid AddNote(WorksSession session, TextNoteKind kind, Guid paragraphId, int offset, string body, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        Guid id = Guid.NewGuid();
        ApplyNoteEdit(session, new SetTextNote(new(id, kind, paragraphId, offset, body.ReplaceLineEndings("\n"))), expectedRevision);
        return id;
    }

    public static EditResult UpdateNote(WorksSession session, Guid id, string body, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(body);
        var snapshot = session.GetSnapshot(expectedRevision);
        var existing = FindNote(snapshot, id);
        return ApplyNoteEdit(session, new SetTextNote(existing with { Body = body.ReplaceLineEndings("\n") }), snapshot.Revision);
    }

    public static EditResult DeleteNote(WorksSession session, Guid id, long? expectedRevision = null) =>
        ApplyNoteEdit(session, new DeleteTextNote(id), expectedRevision);

    public static EditResult SetNoteSettings(WorksSession session, TextNoteSettings? settings, long? expectedRevision = null) =>
        ApplyNoteEdit(session, new SetTextNoteSettings(settings), expectedRevision);

    public static Task<WordNoteLocation?> LocateNoteAsync(WorksSession session, Guid id, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return LocateNoteAsync(session.GetSnapshot(revision), id, cancellationToken);
    }

    internal static async Task<WordNoteLocation?> LocateNoteAsync(DocumentSnapshot snapshot, Guid id, CancellationToken token)
    {
        if (snapshot.Document is not TextDocument document) throw new ArgumentException("仅文字文档支持脚注和尾注。", nameof(snapshot));
        var entry = TextNotes.Resolve(document).FirstOrDefault(item => item.Note.Id == id) ?? throw new ArgumentException("注释不存在。", nameof(id));
        var reference = new WordLayoutAnchor(id, 0, WordAnchorKind.NoteReference);
        var body = new WordLayoutAnchor(id, 0, WordAnchorKind.NoteContent);
        var layout = await DocumentOutput.LocateWordAnchorsAsync(snapshot, [reference, body], token).ConfigureAwait(false);
        if (!layout.Locations.TryGetValue(reference, out var source) || !layout.Locations.TryGetValue(body, out var location)) return null;
        return new(entry.Note, entry.Label, entry.SectionNumber, source.Page, source.PageLabel, source.Top, location.Page, location.PageLabel, location.Top);
    }

    private static TextNote FindNote(DocumentSnapshot snapshot, Guid id) => (snapshot.Document as TextDocument)?.Notes.FirstOrDefault(note => note.Id == id) ??
        throw new ArgumentException("注释不存在。", nameof(id));

    private static EditResult ApplyNoteEdit(WorksSession session, DocumentEdit edit, long? revision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not TextDocument) throw new ArgumentException("仅文字文档支持脚注和尾注。", nameof(session));
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.notes", [edit]));
    }
}
