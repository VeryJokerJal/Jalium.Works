using System.Text.Json;
using Jalium.Works.Engine;

namespace Jalium.Works.Server;

internal static class ValidationJobReport
{
    internal const int MaximumBytes = 128 * 1024;

    internal static async Task<WorksDocumentValidationReport> ReadAsync(Stream stream, CancellationToken token)
    {
        if (stream.Length is <= 0 or > MaximumBytes)
            throw new InvalidDataException("文档验证报告超出结果大小限制。");
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("findings", out var findings) || findings.ValueKind != JsonValueKind.Array ||
            findings.GetArrayLength() > WorksDocumentValidationReport.MaximumFindings)
            throw new JsonException("工作进程未返回完整的文档验证报告。");
        foreach (var finding in findings.EnumerateArray())
            if (finding.ValueKind != JsonValueKind.Object ||
                !finding.TryGetProperty("severity", out var severity) || severity.ValueKind != JsonValueKind.String)
                throw new JsonException("文档验证诊断缺少严重程度。");

        var report = root.Deserialize(WorkerJson.Default.WorksDocumentValidationReport);
        if (report is null || !IsValid(report)) throw new InvalidDataException("文档验证报告无效。");
        return report;
    }

    internal static bool IsValid(WorksDocumentValidationReport report)
    {
        if (!Enum.IsDefined(report.Status) ||
            report.Format is { } format && !Enum.IsDefined(format) ||
            report.Kind is { } kind && !Enum.IsDefined(kind) ||
            report.Findings.IsDefault || report.Findings.Length > WorksDocumentValidationReport.MaximumFindings)
            return false;

        bool valid = report.Status == WorksDocumentValidationStatus.Valid;
        if (valid && (report.Format is null || report.Kind is null)) return false;
        if (valid && report.Format == DocumentFormat.Pdf)
        {
            if (report.Kind != DocumentKind.Pdf || report.PageCount is not (> 0 and <= 4096)) return false;
        }
        else if (report.PageCount is not null) return false;

        bool hasError = false;
        foreach (var item in report.Findings)
        {
            if (item is null || !Enum.IsDefined(item.Severity) ||
                item.Code is not { Length: > 0 and <= 64 } || item.Message is not { Length: > 0 and <= 256 })
                return false;
            if (item.Severity == WorksDocumentValidationSeverity.Error) hasError = true;
        }
        return hasError != valid;
    }

    internal static bool HasWarnings(WorksDocumentValidationReport report) =>
        report.Findings.Any(finding => finding.Severity is WorksDocumentValidationSeverity.Warning or WorksDocumentValidationSeverity.Error);
}
