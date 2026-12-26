using System.Buffers.Binary;
using System.Security.Cryptography;
using Jalium.Works.Sdk;

namespace Jalium.Works.Pdf;

/// <summary>The visible mark and the discussion root in the verified local revision.</summary>
public sealed record PdfAnnotationMatch(PdfAnnotation Annotation, PdfAnnotation Root, string MatchedText);

public static partial class PdfSdk
{
    /// <summary>Resolve a message after checking the downloaded revision. Uses the PDF's contents, never the server snippet.</summary>
    public static async Task<PdfAnnotationMatch?> ResolveAnnotationSearchResultAsync(WorksSession session,
        RemoteSearchNavigation navigation, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        var document = GetDocument(session, revision);
        if (document.Id != navigation.ModelId || navigation.Location is not { Kind: RemoteSearchLocationKind.PdfAnnotation } ||
            navigation.ToEditorLocation() is not RemotePagePresence { PageNumber: var number }) return null;
        PdfPageAnnotations page;
        try { page = await PdfAnnotationFile.ReadAsync(document, number, cancellationToken).ConfigureAwait(false); }
        catch (ArgumentOutOfRangeException) { return null; }
        return PdfReviewMessages.Resolve(document.Id, navigation, page);
    }
}

// The same per-document and per-page identifiers are used for shared review, indexing and local navigation.
// Document and revision authorization remain the responsibility of the archive.
internal static class PdfReviewMessages
{
    internal static IEnumerable<(PdfAnnotation Annotation, PdfAnnotation Root, Guid MessageId, Guid ThreadId)> Project(
        Guid documentId, PdfPageAnnotations page, CancellationToken token = default)
    {
        Guid target = Id(documentId, page.PageNumber);
        var visible = Visible(page);
        foreach (var annotation in page.Annotations)
        {
            token.ThrowIfCancellationRequested();
            if (!visible.ContainsKey(annotation.Address.Index) || FindRoot(visible, annotation) is not { } root) continue;
            yield return (annotation, root, Id(target, annotation.Address.Index), Id(target, root.Address.Index));
        }
    }

    internal static PdfAnnotationMatch? Resolve(Guid modelId, RemoteSearchNavigation navigation, PdfPageAnnotations page)
    {
        if (navigation.ModelId != modelId || modelId == Guid.Empty || navigation.DocumentId == Guid.Empty ||
            navigation.Revision < 0 || navigation.Location is not { Kind: RemoteSearchLocationKind.PdfAnnotation } loc ||
            navigation.ToEditorLocation() is not RemotePagePresence target || target.PageNumber != page.PageNumber) return null;
        foreach (var (message, root, id, thread) in Project(navigation.DocumentId, page))
            if (id == loc.TargetId && thread == loc.ContainerId &&
                RemoteSearchText.ContainsRange(message.Contents, loc.Start, loc.Length))
                return new(message, root, message.Contents.Substring(loc.Start, loc.Length));
        return null;
    }

    internal static Dictionary<int, PdfAnnotation> Visible(PdfPageAnnotations page) =>
        page.Annotations.Where(item => item.IsVisible &&
            item.Bounds.Left < item.Bounds.Right && item.Bounds.Top < item.Bounds.Bottom).ToDictionary(item => item.Address.Index);

    internal static PdfAnnotation? FindRoot(Dictionary<int, PdfAnnotation> visible, PdfAnnotation annotation)
    {
        for (int depth = 0; annotation.ReplyTo is { } parent; depth++)
        {
            if (depth == 64 || parent.PageNumber != annotation.Address.PageNumber || !visible.TryGetValue(parent.Index, out var next)) return null;
            annotation = next;
        }
        return annotation;
    }

    internal static Guid Id(Guid parent, int component)
    {
        Span<byte> input = stackalloc byte[20];
        parent.TryWriteBytes(input);
        BinaryPrimitives.WriteInt32LittleEndian(input[16..], component);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(input, digest);
        return new(digest[..16]);
    }
}
