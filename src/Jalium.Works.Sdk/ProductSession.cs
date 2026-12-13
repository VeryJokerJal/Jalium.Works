using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

internal static class ProductSession
{
    internal static async Task<WorksSession> OpenAsync(Task<WorksSession> opening, DocumentKind kind)
    {
        var session = await opening.ConfigureAwait(false);
        if (session.Kind == kind)
            return session;

        var actual = session.Kind;
        await session.DisposeAsync().ConfigureAwait(false);
        throw WorksSdk.Error("DOCUMENT_KIND_MISMATCH", "open", $"当前模块需要 {kind} 文档，文件类型为 {actual}。", "使用对应的产品 SDK 打开文件。");
    }

    internal static T Read<T>(WorksSession session, long? revision) where T : OfficeDocument =>
        Read<T>(session, revision, out _);

    internal static T Read<T>(WorksSession session, long? revision, out DocumentSnapshot snapshot) where T : OfficeDocument
    {
        ArgumentNullException.ThrowIfNull(session);
        snapshot = session.GetSnapshot(revision);
        return snapshot.Document as T
            ?? throw WorksSdk.Error("DOCUMENT_KIND_MISMATCH", "snapshot", "当前会话与产品模块的文档类型不匹配。", "使用对应的产品 SDK 读取快照。");
    }
}
