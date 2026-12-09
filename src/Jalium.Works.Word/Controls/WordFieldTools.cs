using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private readonly LatestUiRequest _fieldRequest = new();
    private bool _workingFields;

    private void CancelFieldCommand()
    {
        _fieldRequest.Cancel();
        _workingFields = false;
    }

    private async Task RunFieldCommandAsync(WordTableOfContentsOptions? contents = null)
    {
        if (!CanEdit || _workingFields || Session is not { } session) return;
        CommitPendingInput();
        var snapshot = session.Snapshot;
        using var request = _fieldRequest.Begin();
        if (request is null) return;
        _workingFields = true;
        _tools.Refresh();
        try
        {
            var planned = await WordSdk.PrepareFieldCommandAsync(snapshot, contents, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (!ReferenceEquals(session, Session)) return;
                if (planned.Edit is not null)
                    session.Execute(new EditCommand(Guid.NewGuid(), snapshot.Document.Id, snapshot.Revision, "Word", planned.Edit, "Desktop"));
                SetStatus(contents is not null ? "已在文首插入目录。" : planned.Changed > 0 ? $"已更新 {planned.Changed} 个域。" : "未更改域结果。");
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
                SetStatus(contents is null ? $"无法更新域。{error.Message}" : $"无法插入目录。{error.Message}")).ConfigureAwait(false);
        }
        finally
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _workingFields = false;
                _tools.Refresh();
            }).ConfigureAwait(false);
        }
    }
}
