using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static class SharedPdfReview
{
    internal const int MaximumStrokePoints = 2048;

    internal static async Task<RemoteReviewPage> ReadAsync(WorksSession session, Guid documentId, long revision,
        int requestedPage, int offset, CancellationToken token)
    {
        int count = await PageCountAsync(session, token);
        int page = Math.Min(requestedPage, count);
        var data = await ReadAnnotationsAsync(session, page, token);
        var target = new RemoteReviewTarget(Id(documentId, page), $"第 {page} 页",
            data.CanEdit ? null : "已签名的 PDF 保留原批注，可查看这页的讨论。", CanPost: data.CanEdit)
        {
            PdfPageNumber = page
        };
        var visible = Visible(data);
        var messages = new List<RemoteReviewMessage>(visible.Count);
        foreach (var annotation in data.Annotations)
        {
            token.ThrowIfCancellationRequested();
            if (!visible.ContainsKey(annotation.Address.Index) || FindRoot(visible, annotation) is not { } root) continue;
            messages.Add(new(Id(target.Id, root.Address.Index), Id(target.Id, annotation.Address.Index),
                string.IsNullOrWhiteSpace(annotation.Author) ? "未知作者" : annotation.Author, annotation.Contents,
                annotation.CreatedAt, annotation.ReplyTo.HasValue, IsResolved: false)
            {
                CanReply = root.CanReply,
                PdfMarkup = new((RemotePdfReviewKind)annotation.Kind, new(annotation.Bounds.Left, annotation.Bounds.Top,
                    annotation.Bounds.Right, annotation.Bounds.Bottom))
            });
        }
        return SharedReviewComments.Page(revision, page, count, target, offset, messages);
    }

    internal static void Validate(RemoteReviewPost request, RemotePdfReviewPlacement placement)
    {
        if (placement.PageNumber < 1 || !Enum.IsDefined(placement.Kind) ||
            !string.IsNullOrWhiteSpace(request.Cell) || !string.IsNullOrWhiteSpace(request.Quote))
            throw Invalid("请选择有效的 PDF 页面和批注类型。");

        if (request.ThreadId.HasValue || placement.Bounds is null)
        {
            if (placement.Kind != RemotePdfReviewKind.Note || placement.Bounds.HasValue || !placement.Stroke.IsDefaultOrEmpty)
                throw Invalid("页级便笺和回复使用当前页面或线程的位置。");
            return;
        }

        var bounds = placement.Bounds.Value;
        if (!WithinPage(bounds.Left) || !WithinPage(bounds.Right) || !WithinPage(bounds.Top) || !WithinPage(bounds.Bottom) ||
            bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
            throw Invalid("批注区域必须位于旋转后的可见页面内。");

        if (placement.Kind == RemotePdfReviewKind.Ink)
        {
            if (placement.Stroke.IsDefault || placement.Stroke.Length is < 2 or > MaximumStrokePoints ||
                placement.Stroke.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y) ||
                    point.X < bounds.Left || point.X > bounds.Right || point.Y < bounds.Top || point.Y > bounds.Bottom))
                throw Invalid("手绘轨迹必须在批注区域内，并包含 2 至 2048 个采样点。");
        }
        else if (!placement.Stroke.IsDefaultOrEmpty)
            throw Invalid("只有手绘批注可以包含轨迹。");
    }

    internal static async Task<PdfDocument> PostAsync(WorksSession session, Guid documentId, RemoteReviewPost request,
        RemotePdfReviewPlacement placement, string author, CancellationToken token)
    {
        int page = placement.PageNumber;
        Guid target = Id(documentId, page);
        if (target != request.TargetId || page > await PageCountAsync(session, token))
            throw ReviewFailure(409, "REVISION_CONFLICT", "PDF 批注对应的页面已更新。", "刷新审阅位置后重试。", true);
        var data = await ReadAnnotationsAsync(session, page, token);
        if (!data.CanEdit)
            throw ReviewFailure(422, "SHARE_REVIEW_UNSUPPORTED", "已签名的 PDF 不能写入新的共享批注。", "请联系所有者提供可审阅的副本。");

        PdfAnnotationEdit edit;
        if (request.ThreadId is { } thread)
        {
            var root = Visible(data).Values.FirstOrDefault(item =>
                item.CanReply && item.ReplyTo is null && Id(target, item.Address.Index) == thread);
            if (root is null)
                throw ReviewFailure(409, "REVISION_CONFLICT", "PDF 批注线程已更新或无法回复。", "刷新当前页面后重试。", true);
            edit = new PdfAnnotationEdit.Reply(root.Address, request.Body, author);
        }
        else
        {
            var bounds = placement.Bounds ?? NotePosition(data);
            ImmutableArray<PdfAnnotationPoint> stroke = placement.Stroke.IsDefaultOrEmpty
                ? [] : [.. placement.Stroke.Select(point => new PdfAnnotationPoint(point.X, point.Y))];
            edit = new PdfAnnotationEdit.Add(page, new((PdfAnnotationKind)placement.Kind,
                new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom), request.Body, author, stroke));
        }

        try { return await PdfSdk.EditAnnotationsAsync(session, edit, cancellationToken: token); }
        catch (ArgumentException) { throw Invalid("批注在此页上的尺寸或轨迹无效。"); }
        catch (Exception failure) when (failure is InvalidDataException or NotSupportedException or InvalidOperationException)
        {
            throw Unsupported();
        }
    }

    private static async Task<int> PageCountAsync(WorksSession session, CancellationToken token)
    {
        if (session.GetSnapshot().Document is not PdfDocument pdf) throw Invalid("PDF 批注需要 PDF 文档。");
        try { return await PdfPageComposer.GetPageCountAsync(pdf, token); }
        catch (Exception failure) when (failure is InvalidDataException or NotSupportedException) { throw Unsupported(); }
    }

    private static async Task<PdfPageAnnotations> ReadAnnotationsAsync(WorksSession session, int page, CancellationToken token)
    {
        try { return await PdfSdk.ReadAnnotationsAsync(session, page, cancellationToken: token); }
        catch (Exception failure) when (failure is ArgumentException or InvalidDataException or NotSupportedException or InvalidOperationException)
        {
            throw Unsupported();
        }
    }

    private static bool WithinPage(double value) => value is >= 0 and <= 1;

    private static Dictionary<int, PdfAnnotation> Visible(PdfPageAnnotations page) =>
        page.Annotations.Where(item => item.IsVisible &&
            item.Bounds.Left < item.Bounds.Right && item.Bounds.Top < item.Bounds.Bottom).ToDictionary(item => item.Address.Index);

    private static PdfAnnotation? FindRoot(Dictionary<int, PdfAnnotation> visible, PdfAnnotation annotation)
    {
        for (int depth = 0; annotation.ReplyTo is { } parent; depth++)
        {
            if (depth == 64 || !visible.TryGetValue(parent.Index, out var next)) return null;
            annotation = next;
        }
        return annotation;
    }

    private static RemotePdfReviewBox NotePosition(PdfPageAnnotations page)
    {
        int slot = page.Annotations.Count(item => item.IsVisible && item.ReplyTo is null) % 42;
        double left = .935 - slot / 14 * .046;
        double top = .04 + slot % 14 * .062;
        return new(left, top, left + .034, top + .032);
    }

    private static Guid Id(Guid parent, int component)
    {
        Span<byte> input = stackalloc byte[20];
        parent.TryWriteBytes(input);
        BinaryPrimitives.WriteInt32LittleEndian(input[16..], component);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(input, digest);
        return new(digest[..16]);
    }

    private static JobFailure ReviewFailure(int status, string code, string message, string action, bool retryable = false) =>
        new(status, WorksSdk.Diagnostic(code, "shared-review", message, action, retryable));

    private static JobFailure Invalid(string message) => DocumentArchive.Invalid(message);
    private static JobFailure Unsupported() => ReviewFailure(422, "SHARE_REVIEW_UNSUPPORTED",
        "此 PDF 无法读取或写入共享批注。", "请联系所有者提供受支持的 PDF 副本。");
}
