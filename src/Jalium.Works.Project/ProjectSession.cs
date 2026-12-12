using System.Security.Cryptography;
using System.Text.Json;
using Jalium.Works.Engine;

namespace Jalium.Works.Project;

public static partial class ProjectSdk
{
    public static ProjectSession FromPlan(ProjectPlan plan) => new(Schedule(plan));

    public static Task<ProjectSession> OpenAsync(string path, CancellationToken token = default)
        => ProjectStore.OpenAsync(path, false, token);

    public static Task<ProjectSession> OpenOrCreateAsync(string path, CancellationToken token = default)
        => ProjectStore.OpenAsync(path, true, token);

    public static async Task SaveCopyAsync(ProjectPlan plan, string path, CancellationToken token = default)
    {
        _ = Schedule(plan, token: token);
        _ = await ProjectStore.WriteAsync(Path.GetFullPath(path), plan, null, token).ConfigureAwait(false);
    }
}

/// <summary>Serializes revisions. A failed validation or write leaves both history stacks untouched.</summary>
public sealed class ProjectSession
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<ProjectPlan> undo = [], redo = [];
    private volatile ProjectSchedule current;
    private string? digest;
    public string? StoragePath { get; }
    public ProjectSchedule Current => current;
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;

    internal ProjectSession(ProjectSchedule schedule, string? path = null, string? digest = null)
        => (current, StoragePath, this.digest) = (schedule, path, digest);

    public Task<ProjectSchedule> ApplyAsync(ProjectPlan draft, CancellationToken token = default)
        => ChangeAsync(draft.Revision, draft, null, token);
    public Task<ProjectSchedule> UndoAsync(long expectedRevision, CancellationToken token = default)
        => ChangeAsync(expectedRevision, null, undo, token);
    public Task<ProjectSchedule> RedoAsync(long expectedRevision, CancellationToken token = default)
        => ChangeAsync(expectedRevision, null, redo, token);

    private async Task<ProjectSchedule> ChangeAsync(long revision, ProjectPlan? draft, List<ProjectPlan>? history,
        CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var before = current.Plan;
            if (revision != before.Revision || draft is not null && draft.Id != before.Id)
                throw new InvalidOperationException("项目或修订号已更改，请刷新后重试。");
            if (history is { Count: 0 }) throw new InvalidOperationException("没有可执行的历史操作。");
            var next = (draft ?? history![^1]) with { Revision = checked(revision + 1) };
            var result = ProjectSdk.Schedule(next, token: token);
            if (StoragePath is not null)
                digest = await ProjectStore.WriteAsync(StoragePath, next, digest, token).ConfigureAwait(false);
            if (history is null) redo.Clear();
            else history.RemoveAt(history.Count - 1);
            var target = history == undo ? redo : undo;
            if (target.Count == 50) target.RemoveAt(0);
            target.Add(before);
            current = result;
            return result;
        }
        finally { gate.Release(); }
    }
}

internal static class ProjectStore
{
    private const int MaximumBytes = 16 * 1024 * 1024;

    internal static async Task<ProjectSession> OpenAsync(string path, bool create, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        if (create && !File.Exists(path))
            return new(ProjectSdk.Schedule(ProjectSdk.Create("我的项目", DateOnly.FromDateTime(DateTime.Today)), token: token), path);
        byte[] bytes = await ReadAsync(path, token).ConfigureAwait(false);
        ProjectPlan plan;
        try
        {
            plan = JsonSerializer.Deserialize(bytes, ProjectJson.Default.ProjectPlan)
                ?? throw new InvalidDataException("项目文件为空。");
        }
        catch (JsonException ex) { throw new InvalidDataException("项目文件格式错误或使用了尚未支持的字段。", ex); }
        return new(ProjectSdk.Schedule(plan, token: token), path, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static async Task<byte[]> ReadAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is < 1 or > MaximumBytes) throw new InvalidDataException("项目文件为空或超过 16 MiB。");
        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    internal static async Task<string> WriteAsync(string path, ProjectPlan plan, string? expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(plan, ProjectJson.Default.ProjectPlan);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("项目文件超过 16 MiB。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var gate = new FileStream(path + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1, FileOptions.DeleteOnClose);
        string? actual = File.Exists(path)
            ? Convert.ToHexString(SHA256.HashData(await ReadAsync(path, token).ConfigureAwait(false))) : null;
        if (actual != expected) throw new IOException("项目文件已被其他会话更改，请重新打开。");
        await AtomicFile.WriteAsync(path, bytes, expected is not null, token).ConfigureAwait(false);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
