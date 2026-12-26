using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Jalium.Works.Notes;

internal sealed record NotesDeltaDocument(int Version, Guid WorkspaceId, long BaseRevision, long Revision,
    string BaseDigest, string ResultDigest, NotesDeltaList<NotesNode> Nodes, NotesDeltaList<NotesObject> Objects,
    NotesDeltaList<NotesAsset> Assets, NotesDeltaList<NotesPageVersion> History);

internal sealed record NotesDeltaList<T>(ImmutableArray<T> Upserts, ImmutableArray<Guid> Removed, ImmutableArray<Guid> Order)
    where T : class
{
    internal static NotesDeltaList<T> Compare(ImmutableArray<T> before, ImmutableArray<T> next, Func<T, Guid> id, Func<T, T, bool> same)
    {
        var old = before.ToDictionary(id);
        var current = next.Select(id).ToHashSet();
        var edits = next.Where(item => !old.TryGetValue(id(item), out var original) || !same(original, item)).ToImmutableArray();
        var existingThenNew = before.Select(id).Where(current.Contains).Concat(next.Select(id).Where(key => !old.ContainsKey(key)));
        return new(edits, [.. before.Select(id).Where(key => !current.Contains(key))],
            existingThenNew.SequenceEqual(next.Select(id)) ? [] : [.. next.Select(id)]);
    }

    internal ImmutableArray<T> Apply(ImmutableArray<T> before, Func<T, Guid> id, int limit)
    {
        if (Upserts.IsDefault || Removed.IsDefault || Order.IsDefault || Upserts.Length > limit ||
            Removed.Length > before.Length || Order.Length > limit) NotesValidation.Invalid();
        var all = before.ToDictionary(id);
        var touched = new HashSet<Guid>();
        foreach (var key in Removed)
            if (!touched.Add(key) || !all.Remove(key)) NotesValidation.Invalid();
        var appended = new List<Guid>();
        foreach (var item in Upserts)
        {
            if (item is null) NotesValidation.Invalid();
            var key = id(item);
            if (!touched.Add(key)) NotesValidation.Invalid();
            if (!all.ContainsKey(key)) appended.Add(key);
            all[key] = item;
        }
        if (all.Count > limit) NotesValidation.Invalid();
        if (Order.IsEmpty) return [.. before.Select(id).Where(all.ContainsKey).Concat(appended).Select(key => all[key])];
        if (Order.Length != all.Count || !Order.ToHashSet().SetEquals(all.Keys)) NotesValidation.Invalid();
        return [.. Order.Select(key => all[key])];
    }
}

public static partial class NotesSdk
{
    /// <summary>Produces a local change set without recopying unchanged attachments or locked sections.</summary>
    public static byte[] ExportChanges(NotesSnapshot basis, NotesSnapshot next)
    {
        ArgumentNullException.ThrowIfNull(basis);
        ArgumentNullException.ThrowIfNull(next);
        NotesValidation.Validate(basis);
        NotesValidation.Validate(next);
        if (basis.Id != next.Id || next.Revision <= basis.Revision)
            throw new NotesConflictException("请选择同一本笔记的较新版本。");
        NotesEquality.RequireSameProtection(basis, next);
        NotesProtection.CheckTransition(basis, next);
        var document = new NotesDeltaDocument(1, basis.Id, basis.Revision, next.Revision, SyncDigest(basis), SyncDigest(next),
            NotesDeltaList<NotesNode>.Compare(basis.Nodes, next.Nodes, item => item.Id, NotesEquality.Same),
            NotesDeltaList<NotesObject>.Compare(basis.Objects, next.Objects, item => item.Id, NotesEquality.Same),
            NotesDeltaList<NotesAsset>.Compare(basis.Assets, next.Assets, item => item.Id, NotesEquality.Same),
            NotesDeltaList<NotesPageVersion>.Compare(basis.History, next.History, item => item.Id, NotesEquality.Same));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, NotesJson.Default.NotesDeltaDocument);
        if (bytes.Length > NotesValidation.MaximumStoreBytes) throw new InvalidDataException("更改包超出容量。");
        return bytes;
    }

    /// <summary>Reconstructs and verifies a snapshot. Nothing is written to the session or file system.</summary>
    public static NotesSnapshot ApplyChanges(NotesSnapshot basis, ReadOnlyMemory<byte> changes)
    {
        ArgumentNullException.ThrowIfNull(basis);
        NotesValidation.Validate(basis);
        NotesProtection.RequireClosed(basis);
        if (changes.Length is < 1 or > NotesValidation.MaximumStoreBytes) throw new InvalidDataException("更改包为空或超出容量。");
        NotesDeltaDocument? document;
        try { document = JsonSerializer.Deserialize(changes.Span, NotesJson.Default.NotesDeltaDocument); }
        catch (JsonException e) { throw new InvalidDataException("更改包内容无法读取。", e); }
        if (document is not { Version: 1, Nodes: not null, Objects: not null, Assets: not null, History: not null })
            throw new InvalidDataException("不支持此更改包。");
        if (document.WorkspaceId != basis.Id || document.BaseRevision != basis.Revision ||
            document.Revision <= basis.Revision || document.BaseDigest != SyncDigest(basis))
            throw new NotesConflictException("更改包与当前笔记的起始版本不一致。请核对来源。");
        var result = basis with
        {
            Revision = document.Revision,
            Nodes = document.Nodes.Apply(basis.Nodes, item => item.Id, 8192),
            Objects = document.Objects.Apply(basis.Objects, item => item.Id, 8192),
            Assets = document.Assets.Apply(basis.Assets, item => item.Id, 1024),
            History = document.History.Apply(basis.History, item => item.Id, 128)
        };
        NotesValidation.Validate(result);
        NotesProtection.CheckTransition(basis, result);
        if (document.ResultDigest != SyncDigest(result)) throw new InvalidDataException("更改包校验失败。");
        return result;
    }

    private static string SyncDigest(NotesSnapshot snapshot)
    {
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        JsonSerializer.Serialize(stream, new NotesStoreRecord(2, snapshot), NotesJson.Default.NotesStoreRecord);
        stream.FlushFinalBlock();
        return Convert.ToHexString(hash.Hash!);
    }
}
