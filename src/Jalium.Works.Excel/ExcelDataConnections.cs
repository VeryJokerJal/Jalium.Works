using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    public static ImmutableArray<WorkbookDataConnectorInfo> DataConnectors => WorkbookDataConnections.Registered;

    public static ImmutableArray<WorkbookDataConnection> GetDataConnections(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).DataConnections;

    /// <summary>Previews bytes the host explicitly supplied. The API does not open source files or network locations.</summary>
    public static Task<WorkbookDataPreview> PreviewDataConnectionAsync(WorksSession session, WorkbookDataConnectionDefinition definition,
        ReadOnlyMemory<byte> source, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Length > WorkbookDataConnections.MaximumBytes) throw new InvalidDataException("连接源超出 4 MiB 预算。");
        var bytes = source.ToArray();
        var snapshot = session.GetSnapshot(revision);
        return Task.Run(() => WorkbookDataConnections.Preview(snapshot, definition, bytes, DateTimeOffset.UtcNow, cancellationToken),
            cancellationToken);
    }

    /// <summary>Previews a registered connector using a runtime binding supplied by the host.</summary>
    public static Task<WorkbookDataPreview> PreviewBoundDataConnectionAsync(WorksSession session, WorkbookDataConnectionDefinition definition,
        WorkbookDataInput input, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        return session.RunEditorOperationAsync((engine, ct) =>
            WorkbookConnectorReader.PreviewAsync(engine, snapshot, definition, input, ct), cancellationToken);
    }

    /// <summary>Previews an individual query under an explicit policy for combining cached source results.</summary>
    public static Task<WorkbookDataPreview> PreviewBoundDataConnectionAsync(WorksSession session, WorkbookDataPrivacyOptions privacy,
        WorkbookDataConnectionDefinition definition, WorkbookDataInput input, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(privacy);
        ArgumentNullException.ThrowIfNull(definition);
        var snapshot = session.GetSnapshot(revision);
        WorkbookDataRefresh.ValidatePrivacy(WorkbookDataConnections.WritableWorkbook(snapshot.Document), definition, privacy);
        return session.Start(token => WorkbookConnectorReader.PreviewAsync(session.GetEditorSession(), snapshot, definition, input, token),
            cancellationToken, "excel.data-connections");
    }

    public static EditResult ApplyDataConnection(WorksSession session, WorkbookDataPreview preview, bool acceptSchemaChange = false,
        Guid? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var prepared = WorkbookDataConnections.PrepareApply(preview, acceptSchemaChange);
        return session.ApplyCommands(new(prepared.DocumentId, prepared.BaseRevision, idempotencyKey ?? prepared.CommandId,
            "excel.data-connections", [prepared.Edit]));
    }

    public static EditResult RemoveDataConnection(WorksSession session, Guid connectionId, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.data-connections",
            [new RemoveWorkbookDataConnection(connectionId)]));
    }
}
