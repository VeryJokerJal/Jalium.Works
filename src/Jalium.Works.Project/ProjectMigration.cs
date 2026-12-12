using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using Jalium.Works.Engine;

namespace Jalium.Works.Project;

public enum ProjectImportFormat { ProjectXml, PlannerJson, Mpp }
public enum MigrationSeverity { Notice, Loss, Blocked }
public sealed record MigrationIssue(MigrationSeverity Severity, string Location, string Field, string Message);

/// <summary>A read-only conversion preview. Nothing is written until a host explicitly requests a new file.</summary>
public sealed class ProjectMigration
{
    public ProjectImportFormat Format { get; }
    public ProjectSchedule? Schedule { get; }
    public ImmutableArray<MigrationIssue> Issues { get; }
    public bool CanSave => Schedule is not null;

    internal ProjectMigration(ProjectImportFormat format, ProjectSchedule? schedule, IEnumerable<MigrationIssue> issues)
        => (Format, Schedule, Issues) = (format, schedule, [.. issues.OrderByDescending(i => i.Severity)]);

    public Task SaveCopyAsync(string destination, CancellationToken token = default)
    {
        if (Schedule is null) throw new InvalidOperationException("迁移被阻止，请先处理报告中的问题。");
        if (!Path.GetExtension(destination).Equals(".jplan", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请为新计划选择 .jplan 文件。", nameof(destination));
        return ProjectSdk.SaveCopyAsync(Schedule.Plan, destination, token);
    }

    public Task SaveReportAsync(string destination, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.GetExtension(destination).Equals(".txt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("迁移报告请保存为 .txt。", nameof(destination));
        var report = new StringBuilder().AppendLine($"Jalium Works · {Format} · 迁移检查");
        report.AppendLine(Schedule is { } s
            ? $"可另存为新计划 · {s.Rows.Length} 项任务 · {s.Plan.Resources.Length} 项资源 · {s.Plan.Baselines.Length} 条基线"
            : "无法生成计划");
        foreach (var issue in Issues)
            report.AppendLine($"[{issue.Severity}] {issue.Location} · {issue.Field}  {issue.Message}");
        return AtomicFile.WriteAsync(Path.GetFullPath(destination), Encoding.UTF8.GetBytes(report.ToString()), false, token);
    }
}

public static partial class ProjectSdk
{
    public static ProjectMigration PreviewMigration(ReadOnlyMemory<byte> content, ProjectImportFormat format,
        CancellationToken token = default) => new ProjectImport(token).Preview(content, format);

    public static async Task<ProjectMigration> PreviewMigrationAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var format = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".xml" => ProjectImportFormat.ProjectXml,
            ".json" => ProjectImportFormat.PlannerJson,
            ".mpp" => ProjectImportFormat.Mpp,
            _ => throw new InvalidDataException("请选择 Project XML 或 Planner JSON 文件。")
        };
        if (format == ProjectImportFormat.Mpp) return PreviewMigration(default, format, token);
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length > ProjectImport.MaxBytes) throw new InvalidDataException("计划源文件超过 16 MiB。");
        byte[] bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return await Task.Run(() => PreviewMigration(bytes, format, token), token).ConfigureAwait(false);
    }
}

internal sealed partial class ProjectImport(CancellationToken token)
{
    internal const int MaxBytes = 16 * 1024 * 1024;
    private readonly List<MigrationIssue> issues = [];
    private readonly Dictionary<Guid, (string Location, DateOnly? Start, DateOnly? Finish)> dates = [];
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal ProjectMigration Preview(ReadOnlyMemory<byte> input, ProjectImportFormat format)
    {
        token.ThrowIfCancellationRequested();
        if (format == ProjectImportFormat.Mpp)
        {
            issues.Add(new(MigrationSeverity.Blocked, "MPP", "格式", "无法读取二进制 MPP。请从原应用导出 Project XML 后再检查。"));
            foreach (string field in new[] { "基线", "约束", "宏", "资源日历" })
                Notice("MPP", field, "无法检查此项，不能确认原文件中是否存在或能否保留。");
            return new(format, null, issues);
        }
        try
        {
            if (input.Length is 0 or > MaxBytes) throw new InvalidDataException("计划源文件为空或超过 16 MiB。");
            var plan = format switch
            {
                ProjectImportFormat.ProjectXml => ReadXml(input.ToArray()),
                ProjectImportFormat.PlannerJson => ReadPlanner(input),
                _ => throw new ArgumentOutOfRangeException(nameof(format))
            };
            var result = ProjectSdk.Schedule(plan, token: token);
            foreach (var row in result.Rows)
            {
                if (!dates.TryGetValue(row.Task.Id, out var source)) continue;
                if (source.Start is { } start && start != row.Start)
                    Notice(source.Location, "开始日期", $"原日期 {start:yyyy-MM-dd}，重新排程后为 {row.Start:yyyy-MM-dd}。");
                if (source.Finish is { } end && end != row.Finish)
                    Notice(source.Location, "完成日期", $"原日期 {end:yyyy-MM-dd}，重新排程后为 {row.Finish:yyyy-MM-dd}。");
            }
            if (JsonSerializer.SerializeToUtf8Bytes(plan, ProjectJson.Default.ProjectPlan).Length > MaxBytes)
                throw new InvalidDataException("转换后超过 16 MiB，请拆分源计划。");
            return new(format, result, issues);
        }
        catch (Exception e) when (e is InvalidDataException or XmlException or JsonException or
            FormatException or OverflowException or ArgumentException or InvalidOperationException)
        {
            string message = e is InvalidDataException ? e.Message : "请检查文件结构、字段类型、数值和日期。";
            issues.Add(new(MigrationSeverity.Blocked, "源文件", "无法转换", Clean(message, 400)));
            return new(format, null, issues);
        }
    }

    private static string Clean(string text, int limit = 100) =>
        new(text.Take(limit).Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private void Notice(string location, string field, string message) =>
        Record(MigrationSeverity.Notice, location, field, message);

    private void Loss(string location, string field, string message) =>
        Record(MigrationSeverity.Loss, location, field, message);

    private void Record(MigrationSeverity severity, string location, string field, string message)
    {
        token.ThrowIfCancellationRequested();
        if (issues.Count >= 50_000) throw new InvalidDataException("迁移明细超过 50,000 条，请先拆分源计划。");
        issues.Add(new(severity, location, field, message));
    }

    // Preserve opaque source identities without embedding an account name or address in the identifier.
    private static Guid Id(string scope, string key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(scope + "\0" + key)).AsSpan(0, 16));

    private static DateOnly? Day(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "NA") return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var date)) return date;
        // Retain the calendar date at the source offset, independently of the host time zone.
        if (value.Length > 10 && value[10] == 'T' && DateTimeOffset.TryParse(value, Invariant,
            DateTimeStyles.AssumeUniversal, out var timestamp)) return DateOnly.FromDateTime(timestamp.DateTime);
        throw new InvalidDataException("日期应为 ISO 8601 时间戳或 yyyy-MM-dd。");
    }
}
