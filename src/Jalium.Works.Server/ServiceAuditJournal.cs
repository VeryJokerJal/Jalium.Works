using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AuditEntry(long Sequence, Guid EventId, Guid TraceId, Guid ActorId, Guid? ResourceId, long? Revision,
    RemoteServiceOperation Operation, RemoteAuditStage Stage, DateTimeOffset Time, int? HttpStatus, string? DiagnosticCode,
    long? DurationMilliseconds, Guid? RelatedSubjectId, RemoteDocumentRole? GrantedRole, string Digest);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AuditLedger(int Version, long NextSequence, string Anchor, ImmutableArray<AuditEntry> Entries, string Seal);

internal sealed class ServiceAuditJournal
{
    internal const string Integrity = "HMAC-SHA256";
    private const int SchemaVersion = 1;
    private const int RetentionDays = 90;
    private const int MaximumTenantEvents = 2048;
    private const int MaximumFileBytes = 2 * 1024 * 1024;
    private static readonly string EmptyDigest = new('0', 64);
    private readonly string _folder;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ServiceAuditJournal(ServiceConfiguration configuration) : this(configuration.Root) { }

    internal ServiceAuditJournal(string root) => _folder = Path.Combine(root, "audit");

    internal Task AppendAsync(Guid tenant, AuditEntry entry, CancellationToken token) => Locked(async () =>
    {
        byte[] key = await ReadKeyAsync(token);
        string path = LedgerPath(tenant);
        var ledger = await LoadAsync(tenant, key, token);
        entry = entry with { Sequence = ledger.NextSequence };
        entry = entry with { Digest = EntryDigest(key, tenant, Tail(ledger), entry) };
        var entries = ledger.Entries.Add(entry);
        var expiry = DateTimeOffset.UtcNow.AddDays(-RetentionDays);
        int drop = Math.Max(0, entries.Length - MaximumTenantEvents);
        while (drop < entries.Length && entries[drop].Time < expiry)
            drop++;
        string anchor = drop == 0 ? ledger.Anchor : entries[drop - 1].Digest;
        var updated = new AuditLedger(SchemaVersion, checked(ledger.NextSequence + 1), anchor, entries[drop..], "");
        updated = updated with { Seal = SealDigest(key, tenant, updated) };
        await AtomicFile.WriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(updated, ServiceJson.Default.AuditLedger), true, token);
        return true;
    }, token);

    internal async Task<RemoteDocumentAuditPage> ReadDocumentAsync(Guid tenant, Guid documentId, Guid? after, int limit,
        Guid? hiddenTrace, CancellationToken token)
    {
        if (limit is < 1 or > 100 || after == Guid.Empty)
            throw DocumentArchive.Invalid("审计游标或页大小无效。");
        var source = await ReadAsync(tenant, token);
        var events = source.Where(entry => IsDocumentOperation(entry.Operation) && entry.ResourceId == documentId &&
            entry.TraceId != hiddenTrace).Reverse();
        if (after is { } cursor)
        {
            if (!events.Any(entry => entry.EventId == cursor))
                throw ConversionQueue.Failure(410, "AUDIT_CURSOR_EXPIRED", "审计游标已失效。", "从第一页重新查看。");
            events = events.SkipWhile(entry => entry.EventId != cursor).Skip(1);
        }
        var page = events.Take(limit + 1).ToArray();
        return new(page.Take(limit).Select(entry => new RemoteDocumentAuditEvent(entry.EventId, entry.TraceId, entry.ActorId,
            documentId, entry.Revision, entry.Operation, entry.Stage, entry.Time, entry.HttpStatus, entry.DiagnosticCode,
            entry.RelatedSubjectId, entry.GrantedRole)).ToImmutableArray(),
            page.Length > limit ? page[limit - 1].EventId : null, Integrity, RetentionDays, MaximumTenantEvents);
    }

    internal Task<ImmutableArray<AuditEntry>> ReadAsync(Guid tenant, CancellationToken token) => Locked(async () =>
    {
        if (!File.Exists(LedgerPath(tenant)) && !Directory.Exists(_folder)) return [];
        byte[] key = await ReadKeyAsync(token);
        var ledger = await LoadAsync(tenant, key, token);
        var expiry = DateTimeOffset.UtcNow.AddDays(-RetentionDays);
        return ledger.Entries.Where(entry => entry.Time >= expiry).ToImmutableArray();
    }, token);

    private string LedgerPath(Guid tenant) => Path.Combine(_folder, $"{tenant:N}.json");

    private async Task<byte[]> ReadKeyAsync(CancellationToken token)
    {
        Directory.CreateDirectory(_folder);
        string path = Path.Combine(_folder, "integrity.key");
        if (!File.Exists(path))
        {
            if (Directory.EnumerateFiles(_folder, "*.json").Any())
                throw InvalidLedger();
            var generated = RandomNumberGenerator.GetBytes(32);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var output = new FileStream(path, options);
            // The first key remains available even if the initiating request disconnects.
            await output.WriteAsync(generated, CancellationToken.None);
            output.Flush(flushToDisk: true);
            return generated;
        }

        await using var input = File.OpenRead(path);
        if (input.Length != 32) throw InvalidLedger();
        var key = new byte[32];
        await input.ReadExactlyAsync(key, token);
        return key;
    }

    private async Task<AuditLedger> LoadAsync(Guid tenant, byte[] key, CancellationToken token)
    {
        string path = LedgerPath(tenant);
        if (!File.Exists(path)) return new(SchemaVersion, 1, EmptyDigest, [], "");
        await using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > MaximumFileBytes) throw InvalidLedger();
        var ledger = await JsonSerializer.DeserializeAsync(input, ServiceJson.Default.AuditLedger, token);
        if (ledger is null || ledger.Version != SchemaVersion || ledger.Entries.IsDefault
            || ledger.Entries.Length > MaximumTenantEvents || ledger.NextSequence <= ledger.Entries.Length || !IsHash(ledger.Anchor))
            throw InvalidLedger();

        long sequence = ledger.NextSequence - ledger.Entries.Length;
        string previous = ledger.Anchor;
        foreach (var entry in ledger.Entries)
        {
            if (entry is null || entry.Sequence != sequence++ || !Matches(entry.Digest, EntryDigest(key, tenant, previous, entry)))
                throw InvalidLedger();
            previous = entry.Digest;
        }
        if (!Matches(ledger.Seal, SealDigest(key, tenant, ledger))) throw InvalidLedger();
        return ledger;
    }

    private static string Tail(AuditLedger ledger) => ledger.Entries.Length == 0 ? ledger.Anchor : ledger.Entries[^1].Digest;

    private static string EntryDigest(byte[] key, Guid tenant, string previous, AuditEntry entry) => Sign(key, writer =>
    {
        writer.Write("works-audit-entry-v1");
        writer.Write(tenant.ToByteArray());
        writer.Write(previous);
        writer.Write(entry.Sequence);
        writer.Write(entry.EventId.ToByteArray());
        writer.Write(entry.TraceId.ToByteArray());
        writer.Write(entry.ActorId.ToByteArray());
        WriteOptional(writer, entry.ResourceId, (output, value) => output.Write(value.ToByteArray()));
        WriteOptional(writer, entry.Revision, (output, value) => output.Write(value));
        writer.Write((int)entry.Operation);
        writer.Write((int)entry.Stage);
        writer.Write(entry.Time.UtcTicks);
        writer.Write(entry.Time.Offset.Ticks);
        WriteOptional(writer, entry.HttpStatus, (output, value) => output.Write(value));
        writer.Write(entry.DiagnosticCode is not null);
        if (entry.DiagnosticCode is { } code) writer.Write(code);
        WriteOptional(writer, entry.DurationMilliseconds, (output, value) => output.Write(value));
        WriteOptional(writer, entry.RelatedSubjectId, (output, value) => output.Write(value.ToByteArray()));
        WriteOptional(writer, entry.GrantedRole, (output, value) => output.Write((int)value));
    });

    private static void WriteOptional<T>(BinaryWriter writer, T? value, Action<BinaryWriter, T> write) where T : struct
    {
        writer.Write(value.HasValue);
        if (value is { } available) write(writer, available);
    }

    private static string SealDigest(byte[] key, Guid tenant, AuditLedger ledger) => Sign(key, writer =>
    {
        writer.Write("works-audit-seal-v1");
        writer.Write(tenant.ToByteArray());
        writer.Write(ledger.Anchor);
        writer.Write(Tail(ledger));
        writer.Write(ledger.NextSequence);
        writer.Write(ledger.Entries.Length);
    });

    private static string Sign(byte[] key, Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream(512);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        write(writer);
        writer.Flush();
        return Convert.ToHexString(HMACSHA256.HashData(key, buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
    }

    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(c => char.IsAsciiHexDigitUpper(c));

    private static bool Matches(string? actual, string expected) => IsHash(actual) &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual!), Convert.FromHexString(expected));

    private static bool IsDocumentOperation(RemoteServiceOperation operation) => operation is
        >= RemoteServiceOperation.ImportDocument and <= RemoteServiceOperation.ReadDocumentAudit or RemoteServiceOperation.ExportPortability or
        RemoteServiceOperation.ChangeFileSpace or RemoteServiceOperation.GrantLinkDelegation or
        RemoteServiceOperation.ListLinkDelegations or RemoteServiceOperation.RevokeLinkDelegation or
        RemoteServiceOperation.BeginDocumentUpload or RemoteServiceOperation.AppendDocumentUpload or RemoteServiceOperation.CancelDocumentUpload or
        RemoteServiceOperation.NameDocumentVersion or RemoteServiceOperation.CompareDocumentVersions;

    private static JobFailure InvalidLedger() =>
        ConversionQueue.Failure(503, "AUDIT_INTEGRITY_FAILED", "审计记录未通过完整性校验。", "请管理员检查审计存储。");

    private async Task<T> Locked<T>(Func<Task<T>> operation, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return await operation(); }
        catch (JsonException) { throw InvalidLedger(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw ConversionQueue.Failure(503, "AUDIT_UNAVAILABLE", "审计存储暂时不可用。", "请管理员检查审计服务。", true);
        }
        finally { _gate.Release(); }
    }
}
