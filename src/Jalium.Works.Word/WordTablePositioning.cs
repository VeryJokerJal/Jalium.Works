using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Gets a body table's floating position, or null for an inline table.</summary>
    public static TextTableFloatingPosition? GetTableFloatingPosition(WorksSession session, Guid tableId, long? revision = null) =>
        FindTable(StyleDocument(session, revision), tableId).FloatingPosition;

    /// <summary>Positions a body table with text wrapping. Passing null returns it to the text flow.</summary>
    public static EditResult SetTableFloatingPosition(WorksSession session, Guid tableId, TextTableFloatingPosition? position,
        long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "word.table.position",
            [new SetTextTableFloatingPosition(tableId, position)]));
    }
}
