using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>Evidence in the current source package, without certificate or trust validation.</summary>
public enum PresentationSignatureStatus { NotInspected, NoneDetected, PresentUnverified }

public sealed record PresentationProtectionInfo(
    bool IsReadOnly, bool IsSlideShowFile, bool IsMarkedAsFinal, bool HasModificationPassword,
    bool HasOpenPassword, PresentationSignatureStatus SignatureStatus);

public static partial class PowerPointSdk
{
    /// <summary>Opens a presentation without edit rights, regardless of its format or password.</summary>
    public static Task<WorksSession> OpenForShowAsync(string path, string? password = null,
        CancellationToken cancellationToken = default) =>
        ProductSession.OpenAsync(WorksSdk.Guard(async () => new WorksSession(
            await DocumentStore.OpenFileAsync(path, password, cancellationToken, readOnly: true).ConfigureAwait(false)), "open"),
            DocumentKind.Presentation);

    public static Task<WorksSession> OpenForShowAsync(Stream input, WorksOpenOptions options, string? password = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var view = options with { ReadOnly = true };
        return password is null ? OpenAsync(input, view, cancellationToken) :
            OpenProtectedAsync(input, view, password, cancellationToken);
    }

    public static PresentationProtectionInfo GetProtection(WorksSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return GetProtection(session.GetEditorSession());
    }

    internal static PresentationProtectionInfo GetProtection(DocumentSession session)
    {
        var capture = session.Capture();
        if (capture.Snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("当前会话不是演示文稿。", nameof(session));
        var format = capture.Source?.Format;
        var signature = capture.Source?.HasPresentationSignature == true ? PresentationSignatureStatus.PresentUnverified :
            format is { } native && (native.IsPresentationPackage() || native == DocumentFormat.Odp)
                ? PresentationSignatureStatus.NoneDetected : PresentationSignatureStatus.NotInspected;
        return new(session.IsReadOnly, format is DocumentFormat.Ppsx or DocumentFormat.Ppsm, deck.IsMarkedAsFinal,
            deck.HasModificationPassword, capture.Protection is not null, signature);
    }

    /// <summary>Evaluates the actual final-copy conversion for the specified source revision.</summary>
    public static SavePreview PreviewFinalCopy(WorksSession session, long revision, DocumentFormat format = DocumentFormat.Ppsx)
    {
        ArgumentNullException.ThrowIfNull(session);
        return DocumentStore.PreviewFinalPresentation(session.GetEditorSession(), format, revision);
    }

    /// <summary>Publishes a revision-bound copy marked as final. The source remains editable and unchanged.
    /// The optional password encrypts the output independently of the final flag.</summary>
    public static Task<WriteReceipt> SaveFinalCopyAsync(WorksSession session, Stream output, long revision,
        DocumentFormat format = DocumentFormat.Ppsx, bool allowLoss = false, string? password = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.SaveFinalPresentationAsync(output, format, revision, allowLoss, password, cancellationToken);
    }
}
