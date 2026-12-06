using Jalium.UI.Input;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private EditorComposition? _bodyComposition;
    private bool _bodyImeCommitPending;

    private bool HasInputComposition => _bodyComposition?.IsComposing == true || _pageView?.HasInputComposition == true;

    private void BindBodyComposition()
    {
        if (_editor is not { } editor) return;
        _bodyComposition = new(editor);
        _bodyComposition.Accepted += BodyCompositionAccepted;
    }

    private void UnbindBodyComposition()
    {
        if (_bodyComposition is { } composition)
        {
            composition.Accepted -= BodyCompositionAccepted;
            composition.Dispose();
            _bodyComposition = null;
        }
        _bodyImeCommitPending = false;
    }

    private void BodyCompositionAccepted(object? sender, CompositionResultEventArgs e)
    {
        _typingGroup = Guid.Empty;
        _bodyImeCommitPending = true;
        // The native input packet can deliver the committed text after this notification.
        Dispatcher.BeginInvoke(() => _bodyImeCommitPending = false);
    }
}
