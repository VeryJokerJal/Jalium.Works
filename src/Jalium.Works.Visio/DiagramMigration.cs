using System.Collections.Immutable;
using System.Text;
using System.Xml;
using Jalium.Works.Engine;

namespace Jalium.Works.Visio;

public enum DiagramImportFormat { Vsdx, Vsdm, Vsd }
public enum DiagramImportSeverity { Note, Loss, Blocked }

public sealed record DiagramImportIssue(DiagramImportSeverity Severity, string Location, string Code, string Message);

/// <summary>Source expressions remain inert even if their syntax resembles an editable formula.</summary>
public sealed record DiagramSourceFormula(string Cell, string Expression, string CachedValue);

public sealed class DiagramMigration
{
    internal DiagramMigration(DiagramImportFormat format, DiagramDocument? draft, IEnumerable<DiagramImportIssue> issues) =>
        (Format, Draft, Issues) = (format, draft, [.. issues.OrderByDescending(x => x.Severity)]);

    public DiagramImportFormat Format { get; }
    public DiagramDocument? Draft { get; }
    public ImmutableArray<DiagramImportIssue> Issues { get; }
    public bool CanSave => Draft is not null && !Issues.Any(i => i.Severity == DiagramImportSeverity.Blocked);
    public bool RequiresConfirmation => Issues.Any(i => i.Severity == DiagramImportSeverity.Loss);

    public Task SaveCopyAsync(string destination, bool acceptLoss = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (Draft is null || !CanSave) throw new InvalidOperationException("无法为这份文件创建可编辑副本。");
        if (RequiresConfirmation && !acceptLoss) throw new InvalidOperationException("请先确认导入报告中的兼容性限制。");
        if (!Path.GetExtension(destination).Equals(".jdiagram", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择新的 .jdiagram 文件。", nameof(destination));
        return VisioSdk.SaveCopyAsync(Draft, destination, token: token);
    }

    public Task SaveReportAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("兼容性报告需保存为 .txt。", nameof(path));
        var report = new StringBuilder().AppendLine($"Jalium Works · {Format} · 图示导入报告");
        report.AppendLine(Draft is null ? "未生成图示" :
            $"{Draft.Pages.Length} 页，{Draft.Pages.Sum(p => p.Shapes.Length)} 个形状，{Draft.Pages.Sum(p => p.Connectors.Length)} 条连线");
        foreach (var issue in Issues)
            report.AppendLine($"[{issue.Severity}] {issue.Location} · {issue.Code} · {issue.Message}");
        return AtomicFile.WriteAsync(Path.GetFullPath(path), Encoding.UTF8.GetBytes(report.ToString()), false, token);
    }
}

public static partial class VisioSdk
{
    public static DiagramMigration PreviewMigration(ReadOnlyMemory<byte> content, DiagramImportFormat format,
        CancellationToken token = default)
    {
        if (!Enum.IsDefined(format)) throw new ArgumentOutOfRangeException(nameof(format));
        token.ThrowIfCancellationRequested();
        if (format == DiagramImportFormat.Vsd) return Blocked("BINARY_VSD", "二进制 VSD 暂不支持，请在原应用中另存为 VSDX。");
        if (content.Length is 0 or > VisioPackageImport.MaximumBytes) return Blocked("FILE_LIMIT", "文件为空或超过 32 MiB。");
        try { return new VisioPackageImport(token).Read(content.ToArray(), format); }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or XmlException or OverflowException
            or InvalidOperationException or NotSupportedException or FormatException or IOException)
        {
            return Blocked("PACKAGE_INVALID", "无法读取此图示。请检查文件格式、部件关系和页面尺寸。");
        }

        DiagramMigration Blocked(string code, string reason) =>
            new(format, null, [new(DiagramImportSeverity.Blocked, "文件", code, reason)]);
    }

    public static async Task<DiagramMigration> PreviewMigrationAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var format = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".vsdx" => DiagramImportFormat.Vsdx,
            ".vsdm" => DiagramImportFormat.Vsdm,
            ".vsd" => DiagramImportFormat.Vsd,
            _ => throw new InvalidDataException("请先选择 Visio 文件。")
        };
        if (format == DiagramImportFormat.Vsd) return PreviewMigration(default, format, token);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length is < 1 or > VisioPackageImport.MaximumBytes) return PreviewMigration(default, format, token);
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return PreviewMigration(bytes, format, token);
    }
}
