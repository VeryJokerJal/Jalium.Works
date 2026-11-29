using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Threading;

namespace Jalium.Works.Sdk.UI;

/// <summary>Keeps an editor's preedit state local until the input method confirms it.</summary>
internal sealed class EditorComposition : IDisposable
{
    private readonly TextBox _field;
    private Draft _draft;
    private bool _subscribed, _active, _restoring, _placementPending;
    private Placement? _placement;
    private Window? _window;

    internal EditorComposition(TextBox field)
    {
        _field = field;
        Remember();
        field.Loaded += Loaded;
        field.Unloaded += Unloaded;
        field.TextChanged += TextChanged;
        field.SelectionChanged += SelectionChanged;
        if (field.IsLoaded) Subscribe();
    }

    internal event EventHandler? Accepted;
    internal bool IsComposing => _active || InputMethod.IsComposing && ReferenceEquals(InputMethod.CurrentTarget, _field);
    internal bool IsProvisional => IsComposing || _restoring;

    internal void Cancel()
    {
        if (InputMethod.IsComposing && ReferenceEquals(InputMethod.CurrentTarget, _field))
            InputMethod.CancelComposition();
        if (_active) Finish(accepted: false);
    }

    private void Loaded(object sender, RoutedEventArgs e) => Subscribe();

    private void Unloaded(object sender, RoutedEventArgs e)
    {
        Cancel();
        Unsubscribe();
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        InputMethod.CompositionStarted += Started;
        InputMethod.CompositionEnded += Ended;
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        InputMethod.CompositionStarted -= Started;
        InputMethod.CompositionEnded -= Ended;
    }

    private void TextChanged(object sender, TextChangedEventArgs e) => Remember();
    private void SelectionChanged(object sender, RoutedEventArgs e) => Remember();

    private void Remember()
    {
        if (!IsProvisional)
            _draft = new(_field.Text, _field.SelectionStart, _field.SelectionLength);
    }

    private void Started(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(InputMethod.CurrentTarget, _field) || _active) return;
        _active = true;
        _placement = null;
        _field.LayoutUpdated += UpdatePlacement;
        _window = Window.GetWindow(_field);
        if (_window is not null)
        {
            _window.SizeChanged += WindowGeometryChanged;
            _window.DpiChanged += WindowGeometryChanged;
        }
        QueuePlacement();
    }

    private void Ended(object? sender, CompositionResultEventArgs e)
    {
        if (_active && ReferenceEquals(InputMethod.CurrentTarget, _field))
            Finish(!string.IsNullOrEmpty(e.Result));
    }

    private void Finish(bool accepted)
    {
        _active = false;
        _field.LayoutUpdated -= UpdatePlacement;
        if (_window is not null)
        {
            _window.SizeChanged -= WindowGeometryChanged;
            _window.DpiChanged -= WindowGeometryChanged;
            _window = null;
        }
        _placement = null;
        bool changed = _field.Text != _draft.Text;
        if (!accepted)
        {
            _restoring = true;
            try
            {
                if (changed) _field.Text = _draft.Text;
                _field.Select(_draft.Start, _draft.Length);
            }
            finally { _restoring = false; }
        }
        Remember();
        if (accepted && changed) Accepted?.Invoke(this, EventArgs.Empty);
    }

    internal void QueuePlacement()
    {
        if (!_active || _placementPending) return;
        _placementPending = true;
        _ = _field.Dispatcher.BeginInvoke(() =>
        {
            _placementPending = false;
            if (!_active || !_field.IsKeyboardFocused) return;
            _field.UpdateLayout();
            UpdatePlacement(this, EventArgs.Empty);
        }, DispatcherPriority.Loaded);
    }

    private void WindowGeometryChanged(object? sender, EventArgs e) => QueuePlacement();

    private void UpdatePlacement(object? sender, EventArgs e)
    {
        if (!_field.IsKeyboardFocused || Window.GetWindow(_field) is not { } window)
            return;
        var current = new Placement(window, _field.TransformToAncestor(null),
            new Size(_field.ActualWidth, _field.ActualHeight), window.DpiScale);
        if (_placement == current) return;
        _placement = current;
        window.UpdateImeCompositionWindow();
    }

    public void Dispose()
    {
        Cancel();
        Unsubscribe();
        _field.Loaded -= Loaded;
        _field.Unloaded -= Unloaded;
        _field.TextChanged -= TextChanged;
        _field.SelectionChanged -= SelectionChanged;
    }

    private readonly record struct Draft(string Text, int Start, int Length);
    private readonly record struct Placement(Window Window, Point Origin, Size Size, double Scale);
}
