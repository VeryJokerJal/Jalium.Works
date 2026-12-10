using System.Diagnostics;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class ConversionQueue
{
    internal Task<WorksJob> SubmitSharedPdfPreviewAsync(ServicePrincipal owner, Stream input, Guid key, string extension,
        string expectedDigest, SharedPdfPreviewMode mode, CancellationToken token, Guid? auditTraceId = null) =>
        SubmitCore(owner, input, key, extension, DocumentFormat.Pdf, null, false, token,
            auditTraceId: auditTraceId, sharedPdfPreview: mode, expectedDigest: expectedDigest);

    internal async Task<WorksJob?> FindSharedPdfPreviewByRequestAsync(ServicePrincipal owner, Guid key,
        SharedPdfPreviewMode mode, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (!_idempotent.TryGetValue((owner.TenantId, owner.SubjectId, key), out var id)) return null;
            var entry = _jobs[id];
            if (entry.SharedPdfPreview != mode)
                throw Failure(409, "IDEMPOTENCY_CONFLICT", "共享预览请求与已保存的作业不一致。", "联系管理员检查预览队列。");
            return entry.Status;
        }
        finally { _gate.Release(); }
    }

    internal Task<string> GetSharedPdfPreviewArtifactAsync(ServicePrincipal owner, Guid id, CancellationToken token) =>
        ReadArtifactAsync(owner, id, sharedPdfPreview: true, token);

    private static void UseSharedPdfPreviewWorker(ProcessStartInfo start)
    {
        start.FileName = Environment.ProcessPath ?? throw new IOException("找不到共享预览工作进程。");
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            // The managed server may run as either an apphost or a DLL launched by dotnet.
            string entryPoint = Environment.GetCommandLineArgs()[0];
            start.ArgumentList.Add(Path.GetFullPath(entryPoint));
        }
    }

    private static string SharedPdfPreviewArgument(SharedPdfPreviewMode mode) =>
        mode == SharedPdfPreviewMode.ReviewMarks ? "review" : "page";

    private static int ReadSharedPdfPreviewReceipt(JsonElement report, Stream output, SharedPdfPreviewMode mode)
    {
        if (!report.TryGetProperty("pageCount", out var count) || count.ValueKind != JsonValueKind.Number ||
            !count.TryGetInt32(out int pages) || pages is not (> 0 and <= PdfPageComposer.MaximumPages) ||
            !report.TryGetProperty("mode", out var rendition) || rendition.ValueKind != JsonValueKind.String ||
            !rendition.ValueEquals(SharedPdfPreviewArgument(mode)))
            throw new JsonException("共享预览工作进程返回的页数或权限版本无效。");

        output.Position = 0;
        Span<byte> signature = stackalloc byte[5];
        if (output.ReadAtLeast(signature, signature.Length, false) != signature.Length || !signature.SequenceEqual("%PDF-"u8))
            throw new InvalidDataException("共享预览工作进程未生成 PDF 文件。");
        return pages;
    }
}
