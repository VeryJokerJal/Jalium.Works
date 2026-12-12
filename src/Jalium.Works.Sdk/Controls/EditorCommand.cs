using System.Windows.Input;
using Jalium.UI.Input;

namespace Jalium.Works.Sdk.UI;

/// <summary>A named action from an editor's current command set. Use Id for storage, and Label for display.</summary>
public sealed class EditorCommand
{
    private readonly DocumentPane _owner;
    private readonly object? _binding;
    private readonly ICommand _command;
    private readonly object? _parameter;
    private readonly Func<bool>? _available;

    internal EditorCommand(DocumentPane owner, string id, string label, string keywords, ICommand command,
        object? parameter = null, Func<bool>? available = null)
    {
        _owner = owner;
        _binding = owner.CaptureSessionBinding();
        Id = id;
        Label = label;
        Keywords = keywords;
        _command = command;
        _parameter = parameter;
        _available = available;
    }

    public string Id { get; }
    public string Label { get; }
    public string Keywords { get; }

    /// <summary>Also returns false for a detached or replaced session, or during an IME composition.</summary>
    public bool CanExecute => _owner.Dispatcher.CheckAccess() && _owner.IsCurrentSessionBinding(_binding) &&
        _owner.IsEnabled && !InputMethod.IsComposing && (_available?.Invoke() ?? true) && _command.CanExecute(_parameter);

    /// <summary>Invokes the existing toolbar command. True means the action was dispatched.
    /// Dialogs and asynchronous work may still need to finish.</summary>
    public bool TryExecute()
    {
        if (!CanExecute) return false;
        _command.Execute(_parameter);
        return true;
    }
}
