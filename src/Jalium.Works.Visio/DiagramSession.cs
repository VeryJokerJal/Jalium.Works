using System.Security.Cryptography;
using System.Text.Json;
using Jalium.Works.Engine;

namespace Jalium.Works.Visio;

public static partial class VisioSdk
{
    /// <summary>Creates an in-memory editing session with independent undo and redo history.</summary>
    public static DiagramSession FromDocument(DiagramDocument document)
    {
        Validate(document);
        return new(document);
    }

    public static async Task<DiagramSession> OpenOrCreateAsync(string path, string name = "我的图示",
        DiagramTemplate template = DiagramTemplate.Blank, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        if (File.Exists(path)) return await OpenAsync(path, token).ConfigureAwait(false);
        return new(Create(name, template), path);
    }

    public static async Task<DiagramSession> OpenAsync(string path, CancellationToken token = default)
    {
        path = Path.GetFullPath(path);
        var bytes = await DiagramStore.ReadAsync(path, token).ConfigureAwait(false);
        var document = Deserialize(bytes, token);
        return new(document, path, SHA256.HashData(bytes));
    }

    public static DiagramDocument Deserialize(ReadOnlySpan<byte> bytes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is 0 or > DiagramStore.MaxBytes) throw new InvalidDataException("图示文件为空或超过 16 MiB。");
        try
        {
            var document = JsonSerializer.Deserialize(bytes, DiagramJson.Default.DiagramDocument)
                ?? throw new InvalidDataException("图示文件为空。");
            Validate(document, token);
            return document;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("图示包含无效或尚未支持的字段。", ex);
        }
    }

    public static byte[] Serialize(DiagramDocument document, CancellationToken token = default)
    {
        Validate(document, token);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, DiagramJson.Default.DiagramDocument);
        if (bytes.Length > DiagramStore.MaxBytes) throw new InvalidDataException("图示文件超过 16 MiB。");
        return bytes;
    }

    public static Task SaveCopyAsync(DiagramDocument document, string path, bool overwrite = false,
        CancellationToken token = default) =>
        AtomicFile.WriteAsync(Path.GetFullPath(path), Serialize(document, token), overwrite, token);
}

/// <summary>Commits one immutable draft per edit. For path-based sessions, publish to disk before updating history.</summary>
public sealed class DiagramSession
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<DiagramDocument> _undo = [], _redo = [];
    private volatile DiagramDocument _current;
    private byte[]? _digest;

    internal DiagramSession(DiagramDocument document, string? path = null, byte[]? digest = null) =>
        (_current, StoragePath, _digest) = (document, path, digest);

    public string? StoragePath { get; }
    public DiagramDocument Current => _current;
    public System.Collections.Immutable.ImmutableArray<DiagramIssue> FormulaIssues { get; private set; } = [];
    public bool CanUndo => _undo.Count != 0;
    public bool CanRedo => _redo.Count != 0;

    public Task<DiagramDocument> ApplyAsync(DiagramDocument draft, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return ChangeAsync(draft.Revision, draft, null, token);
    }

    public Task<DiagramDocument> UndoAsync(long revision, CancellationToken token = default) => ChangeAsync(revision, null, _undo, token);
    public Task<DiagramDocument> RedoAsync(long revision, CancellationToken token = default) => ChangeAsync(revision, null, _redo, token);

    private async Task<DiagramDocument> ChangeAsync(long expectedRevision, DiagramDocument? draft,
        List<DiagramDocument>? history, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var before = _current;
            if (before.Revision != expectedRevision || draft is not null && draft.Id != before.Id)
                throw new InvalidOperationException("图示已改变，请刷新后重试。");
            if (history is { Count: 0 }) throw new InvalidOperationException("没有可用的历史记录。");
            if (draft == before) return before;
            var next = (draft ?? history![^1]) with { Revision = checked(before.Revision + 1) };
            VisioSdk.Validate(next, token);
            var calculation = VisioSdk.Calculate(next, token);
            if (draft is not null)
            {
                next = calculation.Draft;
                VisioSdk.CheckLocks(before, next);
            }
            if (StoragePath is not null)
                _digest = await DiagramStore.WriteAsync(StoragePath, next, _digest, token).ConfigureAwait(false);

            history?.RemoveAt(history.Count - 1);
            var destination = history == _undo ? _redo : _undo;
            if (destination.Count >= 100) destination.RemoveAt(0);
            destination.Add(before);
            if (history is null) _redo.Clear();
            FormulaIssues = calculation.Issues;
            _current = next;
            return next;
        }
        finally { _gate.Release(); }
    }
}

internal static class DiagramStore
{
    internal const int MaxBytes = 16 * 1024 * 1024;

    internal static async Task<byte[]> ReadAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length is < 1 or > MaxBytes) throw new InvalidDataException("图示文件为空或超过 16 MiB。");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    internal static async Task<byte[]> WriteAsync(string path, DiagramDocument document, byte[]? expected, CancellationToken token)
    {
        var bytes = VisioSdk.Serialize(document, token);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var gate = new FileStream(path + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1, FileOptions.DeleteOnClose);
        if (expected is null ? File.Exists(path) : !File.Exists(path) ||
            !SHA256.HashData(await ReadAsync(path, token).ConfigureAwait(false)).SequenceEqual(expected))
            throw new IOException("磁盘上的图示发生变化，请重新打开。");
        var digest = SHA256.HashData(bytes);
        await AtomicFile.WriteAsync(path, bytes, expected is not null, token).ConfigureAwait(false);
        return digest;
    }
}
