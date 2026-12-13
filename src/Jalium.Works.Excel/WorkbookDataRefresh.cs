using System.Collections.Immutable;
using System.Text.Json;
using System.Xml;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

/// <summary>Controls whether a query can combine rows from different source groups inside the workbook.</summary>
public enum WorkbookDataCombinePolicy { InWorkbook, SamePrivacyGroup }

/// <summary>Source groups are assigned by the host for a refresh or authoring operation.</summary>
public sealed record WorkbookDataPrivacyOptions(WorkbookDataCombinePolicy Policy = WorkbookDataCombinePolicy.InWorkbook)
{
    public ImmutableDictionary<Guid, string> Groups { get; init; } = ImmutableDictionary<Guid, string>.Empty;
}

public sealed record WorkbookDataRefreshOptions
{
    public WorkbookDataPrivacyOptions Privacy { get; init; } = new();
    public int RetryCount { get; init; } = 1;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(750);

    internal void Validate()
    {
        if (RetryCount is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(RetryCount));
        if (RetryDelay < TimeSpan.Zero || RetryDelay > TimeSpan.FromSeconds(10))
            throw new ArgumentOutOfRangeException(nameof(RetryDelay));
        ArgumentNullException.ThrowIfNull(Privacy);
        ArgumentNullException.ThrowIfNull(Privacy.Groups);
        if (!Enum.IsDefined(Privacy.Policy)) throw new ArgumentOutOfRangeException(nameof(Privacy));
    }
}

public sealed record WorkbookDataRefreshEntry(WorkbookDataConnectionDefinition Definition, int Attempts,
    WorkbookDataPreview? Preview, string? Error = null);

/// <summary>A refresh staged against one workbook revision. Entries are in dependency order.</summary>
public sealed class WorkbookDataRefreshPlan
{
    internal WorkbookDataRefreshPlan(DocumentSnapshot snapshot, ImmutableArray<WorkbookDataRefreshEntry> entries, string? error = null)
    {
        DocumentId = snapshot.Document.Id;
        Revision = snapshot.Revision;
        Entries = entries;
        Error = error;
    }

    internal Guid Id { get; } = Guid.NewGuid();
    public Guid DocumentId { get; }
    public long Revision { get; }
    public ImmutableArray<WorkbookDataRefreshEntry> Entries { get; }
    public string? Error { get; }
    public bool CanApply => Error is null && !Entries.IsEmpty && Entries.All(entry => entry.Error is null && entry.Preview?.CanApply == true);
    public bool RequiresSchemaConsent => Entries.Any(entry => entry.Preview?.RequiresSchemaConsent == true);

    internal ImmutableArray<DocumentEdit> PrepareEdits(bool acceptSchemaChange)
    {
        if (!CanApply) throw new InvalidOperationException("请先解决刷新中的错误。");
        if (RequiresSchemaConsent && !acceptSchemaChange)
            throw new InvalidOperationException("请先确认本次刷新中的数据模式变化。");
        return [.. Entries.Select(entry => entry.Preview!.Command! with { AcceptSchemaChange = acceptSchemaChange })];
    }
}

public sealed record WorkbookDataRefreshResult(WorkbookDataRefreshPlan Plan, EditResult? Applied, string? CommitError = null);

internal static class WorkbookDataRefresh
{
    internal static async Task<WorkbookDataRefreshPlan> PreviewAsync(DocumentSession session, DocumentSnapshot snapshot,
        IReadOnlyDictionary<Guid, WorkbookDataInput> bindings, IEnumerable<Guid>? connectionIds, WorkbookDataRefreshOptions options,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        options.Validate();

        var workbook = WorkbookDataConnections.WritableWorkbook(snapshot.Document);
        ImmutableArray<WorkbookDataConnectionDefinition> order;
        try
        {
            order = Order(workbook, connectionIds, options.Privacy);
        }
        catch (InvalidDataException error) { return new(snapshot, [], error.Message); }
        if (order.IsEmpty) return new(snapshot, [], "没有可刷新的数据连接。");

        // Capture the bindings once. No reader receives another connection's input or credentials.
        var sources = new WorkbookDataInput[order.Length];
        for (int index = 0; index < sources.Length; index++)
        {
            var definition = order[index];
            if (!bindings.TryGetValue(definition.Id, out var input) || input is null)
                return new(snapshot, [new(definition, 0, null, "请为此连接配置当前会话的数据源。")]);
            sources[index] = input;
        }

        var staged = snapshot;
        var entries = ImmutableArray.CreateBuilder<WorkbookDataRefreshEntry>(order.Length);
        for (int index = 0; index < order.Length; index++)
        {
            var definition = order[index];
            var entry = await ReadAsync(session, staged, definition, sources[index], options, token).ConfigureAwait(false);
            if (entry.Error is null && entry.Preview?.Command is { } command)
            {
                try
                {
                    // Stage the exact version downstream queries will read. Consent is checked before the real commit.
                    var prepared = WorkbookDataConnections.Load(staged.Document, command with { AcceptSchemaChange = true }, token);
                    staged = staged with { Document = prepared };
                }
                catch (Exception error) when (CanDescribe(error)) { entry = entry with { Error = Describe(error) }; }
            }
            entries.Add(entry);
            if (entry.Error is not null) break;
        }
        token.ThrowIfCancellationRequested();
        return new(snapshot, entries.ToImmutable());
    }

    internal static void ValidatePrivacy(WorkbookDocument workbook, WorkbookDataConnectionDefinition definition, WorkbookDataPrivacyOptions privacy)
    {
        ArgumentNullException.ThrowIfNull(privacy.Groups);
        if (!Enum.IsDefined(privacy.Policy)) throw new ArgumentOutOfRangeException(nameof(privacy));
        if (privacy.Policy == WorkbookDataCombinePolicy.SamePrivacyGroup)
            Order(workbook, [definition.Id], privacy, definition);
    }

    private static ImmutableArray<WorkbookDataConnectionDefinition> Order(WorkbookDocument workbook, IEnumerable<Guid>? requested,
        WorkbookDataPrivacyOptions privacy, WorkbookDataConnectionDefinition? edited = null)
    {
        var definitions = workbook.DataConnections.ToDictionary(item => item.Definition.Id, item => item.Definition);
        if (edited is not null) definitions[edited.Id] = edited;
        var order = ImmutableArray.CreateBuilder<WorkbookDataConnectionDefinition>();
        var complete = new HashSet<Guid>();
        var pending = new HashSet<Guid>();
        foreach (var id in requested ?? definitions.Keys) Visit(id);
        return order.ToImmutable();

        void Visit(Guid id)
        {
            if (complete.Contains(id)) return;
            if (!definitions.TryGetValue(id, out var definition)) throw new InvalidDataException("请求刷新的连接已移除。");
            if (!pending.Add(id)) throw new InvalidDataException("数据连接引用形成了循环。");
            foreach (var reference in WorkbookDataConnections.ReferencedConnections(definition).Distinct())
            {
                if (!definitions.TryGetValue(reference, out var source))
                    throw new InvalidDataException($"「{definition.Name}」引用的连接已移除。");
                if (privacy.Policy == WorkbookDataCombinePolicy.SamePrivacyGroup &&
                    (!privacy.Groups.TryGetValue(id, out string? group) || string.IsNullOrWhiteSpace(group) ||
                     !privacy.Groups.TryGetValue(reference, out string? sourceGroup) ||
                     !string.Equals(group, sourceGroup, StringComparison.Ordinal)))
                    throw new InvalidDataException($"隐私策略阻止「{definition.Name}」与「{source.Name}」合并。请为两者设置同一隐私组。");
                Visit(reference);
            }
            pending.Remove(id);
            complete.Add(id);
            order.Add(definition);
        }
    }

    private static async Task<WorkbookDataRefreshEntry> ReadAsync(DocumentSession session, DocumentSnapshot snapshot, WorkbookDataConnectionDefinition definition,
        WorkbookDataInput input, WorkbookDataRefreshOptions options, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var preview = await WorkbookConnectorReader.PreviewAsync(session, snapshot, definition, input, token, reportTransientFailure: true)
                    .ConfigureAwait(false);
                string? error = preview.CanApply ? null : preview.Issues.Concat(preview.Steps.SelectMany(step => step.Issues))
                    .FirstOrDefault()?.Message ?? "预览中有阻止加载的问题。";
                return new(definition, attempt, preview, error);
            }
            catch (Exception error) when (CanDescribe(error))
            {
                token.ThrowIfCancellationRequested();
                if (attempt > options.RetryCount || !IsTransient(error))
                    return new(definition, attempt, null, Describe(error));
                var delay = options.RetryDelay * (1 << (attempt - 1));
                if (error is WorkbookTransientReadException { RetryAfter: { } wait } && wait > delay) delay = wait;
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception error) =>
        error is WorkbookTransientReadException or EndOfStreamException ||
        OperatingSystem.IsWindows() && error is IOException && (error.HResult & 0xFFFF) is 32 or 33;

    private static bool CanDescribe(Exception error) => error is InvalidDataException or IOException or InvalidOperationException or
        ArgumentException or UnauthorizedAccessException or NotSupportedException or JsonException or XmlException;

    private static string Describe(Exception error) => error switch
    {
        WorkbookTransientReadException => error.Message,
        FileNotFoundException or DirectoryNotFoundException => "来源文件或目录已找不到，请重新绑定。",
        IOException => "读取来源时发生文件错误，请检查访问权限或占用情况。",
        UnauthorizedAccessException => "无法访问数据源，请检查权限。",
        JsonException or XmlException => "来源文档格式无效。",
        _ => error.Message
    };
}

internal sealed class WorkbookTransientReadException(string message, TimeSpan? retryAfter = null) : IOException(message)
{
    internal TimeSpan? RetryAfter { get; } = retryAfter;
}
