using System.Collections.Immutable;
using System.Xml;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    internal Task<RemoteDocumentHistory> RecentVersionsAsync(ServicePrincipal caller, Guid id, long? before, int limit, CancellationToken token)
        => Locked(async () =>
        {
            var (record, role) = await Authorize(caller, id, RemoteDocumentRole.Reader, token);
            long cutoff = before ?? record.Versions.Length;
            if (cutoff < 0 || cutoff > record.Versions.Length || limit is < 1 or > 100)
                throw Invalid("版本游标或页大小超出范围。");
            int count = (int)Math.Min(cutoff, limit);
            var page = ImmutableArray.CreateBuilder<RemoteDocumentVersion>(count);
            for (int offset = 1; offset <= count; offset++)
                page.Add(record.Versions[(int)cutoff - offset].Public);
            var first = record.Versions[0].Public;
            var conflict = first.ConflictOf is { } origin && first.ConflictBaseRevision is { } baseline
                ? new RemoteRevisionReference(origin, baseline) : null;
            long next = cutoff - count;
            return new RemoteDocumentHistory(record.Name, record.Kind, record.Current.Revision, role,
                page.MoveToImmutable(), next > 0 ? next : null, conflict);
        }, token);

    internal Task<RemoteDocumentVersion> SetVersionLabelAsync(ServicePrincipal caller, Guid id, long revision,
        RemoteVersionLabelRequest request, CancellationToken token) => Locked(async () =>
    {
        var (record, _) = await Authorize(caller, id, RemoteDocumentRole.Editor, token);
        var version = FindVersion(record, revision);
        string? label = NormalizeVersionLabel(request.Label);
        string? expected = NormalizeVersionLabel(request.ExpectedLabel);
        if (version.Label == label) return version;
        if (version.Label != expected)
            throw Error(409, "VERSION_LABEL_CONFLICT", "此版本的名称已更新。", "刷新名称后再保存。", true);
        var named = version with { Label = label };
        int index = (int)revision;
        var replacement = record.Versions[index] with { Public = named };
        await Commit(record with { Versions = record.Versions.SetItem(index, replacement) }, null, token);
        return named;
    }, token);

    private static string? NormalizeVersionLabel(string? label)
    {
        if (label is null) return null;
        if (label.Any(char.IsControl)) throw Invalid("版本名称只能使用单行文本。");
        label = label.Trim();
        if (label.Length > 80) throw Invalid("版本名称最多 80 个字符。");
        try { XmlConvert.VerifyXmlChars(label); }
        catch (XmlException) { throw Invalid("版本名称包含无效字符。"); }
        return label.Length == 0 ? null : label;
    }

    internal async Task<RemoteDocumentComparison> CompareVersionsAsync(ServicePrincipal caller, RemoteDocumentComparisonRequest request,
        CancellationToken token)
    {
        if (request.Before is null || request.After is null || request.Before.DocumentId == Guid.Empty || request.After.DocumentId == Guid.Empty ||
            request.Before.Revision < 0 || request.After.Revision < 0)
            throw Invalid("比较需要两个有效的文档和修订号。");

        var (before, after) = await Locked(ReadVersions, token);
        bool same = before.Version.Sha256.Equals(after.Version.Sha256, StringComparison.OrdinalIgnoreCase);
        if (same) return DescribeComparison(before, after, true, DocumentComparison.Empty);
        if (before.Record.Kind == DocumentKind.Pdf)
            return DescribeComparison(before, after, false, WorksDocumentComparison.DifferentArtifact);

        string work = await BeginWork(token);
        try
        {
            await using var baseline = await OpenAsync(Blob(before.Record, before.Version.Sha256), before.Version.Name, true, token);
            await using var revision = await OpenAsync(Blob(after.Record, after.Version.Sha256), after.Version.Name, true, token);
            var comparison = WorksDocumentComparison.Compare(baseline.GetSnapshot().Document, revision.GetSnapshot().Document, token);
            // Reading the snapshots can take time. Honor revocation on either side before sending document content.
            var (currentBefore, currentAfter) = await Locked(ReadVersions, token);
            return DescribeComparison(currentBefore, currentAfter, false, comparison.TotalChanges == 0
                ? WorksDocumentComparison.DifferentArtifact : comparison);
        }
        finally { EndWork(work); }

        async Task<(VersionToCompare Before, VersionToCompare After)> ReadVersions()
        {
            var (first, _) = await Authorize(caller, request.Before.DocumentId, RemoteDocumentRole.Reader, token);
            var (second, _) = request.After.DocumentId == first.Id ? (first, RemoteDocumentRole.Reader) :
                await Authorize(caller, request.After.DocumentId, RemoteDocumentRole.Reader, token);
            if (first.Kind != second.Kind) throw Invalid("请选择相同类型的文档版本。");
            return (ReadArtifact(first, request.Before.Revision), ReadArtifact(second, request.After.Revision));
        }
    }

    private VersionToCompare ReadArtifact(ArchiveDocument record, long revision)
    {
        var version = FindVersion(record, revision);
        if (!File.Exists(Blob(record, version.Sha256)))
            throw Error(410, "ARTIFACT_MISSING", "要比较的版本制品已不可用。", "通过追踪标识联系服务管理员。");
        return new(record, version);
    }

    private static RemoteDocumentComparison DescribeComparison(VersionToCompare before, VersionToCompare after, bool same, DocumentComparison result)
        => new(new(before.Record.Id, before.Record.Name, before.Version), new(after.Record.Id, after.Record.Name, after.Version), same, result);

    private sealed record VersionToCompare(ArchiveDocument Record, RemoteDocumentVersion Version);
}
