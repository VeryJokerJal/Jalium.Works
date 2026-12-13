using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class DocumentTab
{
    private readonly LatestUiRequest _extensionRequest = new();
    private WorksSession? _extensionSession;
    private WorksExtensionRegistration? _extension;
    private WorksExtensionReviewPane? _extensionPane;

    public WorksExtensionReviewPane? ExtensionPane
    {
        get => _extensionPane;
        private set { if (Set(ref _extensionPane, value)) Notify(nameof(ExtensionVisibility)); }
    }

    public Visibility ExtensionVisibility => WorkspaceModel.Visible(ExtensionPane is not null);
    public WorksCommand NormalizeTextWidth { get; }

    private async Task PreviewWidthAsync()
    {
        if (Busy || Session.IsReadOnly || !Editor.TryCommitPendingInput()) return;
        CloseExtension();
        using var operation = _extensionRequest.Begin();
        if (operation is null) return;
        var session = new WorksSession(Session, ownsSession: false);
        WorksExtensionRegistration? registration = null;
        bool displayed = false;
        try
        {
            registration = WorksTextWidthExtension.Register(session);
            var preview = await registration.PreviewAsync(Guid.NewGuid(), "local", operation.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Frame.Dispatcher, operation, () =>
            {
                if (Session.Snapshot.Revision != preview.Revision || Busy)
                {
                    _workspace.Inform("文档已变化，请重新预览。");
                    return;
                }
                var pane = new WorksExtensionReviewPane { Preview = preview };
                pane.DismissRequested += DismissExtension;
                pane.ApplyRequested += ApplyExtension;
                _extensionSession = session;
                _extension = registration;
                _reviewVisible = _presenceVisible = false;
                CloseCompatibility();
                NotifySidebars();
                ExtensionPane = pane;
                displayed = true;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (WorksSdkException error)
        {
            await UiState.PublishAsync(Frame.Dispatcher, operation, () => _workspace.Inform(error.Message)).ConfigureAwait(false);
        }
        finally
        {
            if (!displayed)
            {
                registration?.Dispose();
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private void ApplyExtension(object? sender, EventArgs args)
    {
        if (!ReferenceEquals(sender, ExtensionPane) || _extensionSession is not { } session ||
            ExtensionPane?.Preview?.Batch is not { } batch || Busy || !Editor.TryCommitPendingInput()) return;
        try
        {
            if (Session.Snapshot.Revision != batch.BaseRevision)
            {
                ExtensionPane.InvalidatePreview("文档已更新，请关闭后重新预览。");
                return;
            }
            session.ApplyObjects(batch);
            CloseExtension();
            Editor.Activate();
            _workspace.Inform($"已应用 {batch.Changes.Length} 项修改，可一次撤销。");
        }
        catch (WorksSdkException error) { ExtensionPane?.InvalidatePreview(error.Message); }
    }

    private void DismissExtension(object? sender, EventArgs args)
    {
        if (!ReferenceEquals(sender, ExtensionPane)) return;
        CloseExtension();
        Editor.Activate();
    }

    private void CloseExtension()
    {
        _extensionRequest.Cancel();
        if (ExtensionPane is { } pane)
        {
            pane.DismissRequested -= DismissExtension;
            pane.ApplyRequested -= ApplyExtension;
            pane.Preview = null;
            ExtensionPane = null;
        }
        _extension?.Dispose();
        _extension = null;
        if (_extensionSession is { } session) _ = session.DisposeAsync();
        _extensionSession = null;
    }
}
