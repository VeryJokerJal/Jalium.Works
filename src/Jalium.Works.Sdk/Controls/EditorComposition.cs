using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Threading;

namespace Jalium.Works.Sdk.UI;

/// <summary>Keeps an editor's preedit state local until the input method confirms it.</summary>
internal sealed class EditorComposition : IDisposable
{
    private readonly FrameworkElement _field;
    private GridEditText _draft;
    private bool _subscribed, _active, _restoring, _placementPending, _caretPending;
    private Placement? _placement;
    private Window? _window;

    internal EditorComposition(FrameworkElement field)
    {
        _field = field;
        field.Loaded += Loaded;
        field.Unloaded += Unloaded;
        if (field is TextBox textBox)
        {
            Remember();
            textBox.TextChanged += TextChanged;
            textBox.SelectionChanged += SelectionChanged;
            textBox.PreviewKeyDown += PreviewNavigation;
            textBox.PreviewMouseDown += PreviewPointer;
            textBox.PreviewMouseUp += PreviewPointer;
        }
        if (field.IsLoaded) Subscribe();
    }

    internal event EventHandler<CompositionResultEventArgs>? Accepted;
    internal event EventHandler? ActivityChanged;
    internal event EventHandler? CaretMoved;
    internal bool IsComposing => _active || InputMethod.IsComposing && ReferenceEquals(InputMethod.CurrentTarget, _field);
    internal bool IsProvisional => IsComposing || _restoring;

    internal void Cancel()
    {
        if (InputMethod.IsComposing && ReferenceEquals(InputMethod.CurrentTarget, _field))
            InputMethod.CancelComposition();
        if (_active) Finish(new CompositionResultEventArgs(null));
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
        InputMethod.CompositionUpdated += Updated;
        InputMethod.CompositionEnded += Ended;
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        InputMethod.CompositionStarted -= Started;
        InputMethod.CompositionUpdated -= Updated;
        InputMethod.CompositionEnded -= Ended;
    }

    private void TextChanged(object sender, TextChangedEventArgs e) => Remember();
    private void SelectionChanged(object sender, RoutedEventArgs e) => Remember();

    private void PreviewNavigation(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.Up or Key.Down or Key.PageUp or Key.PageDown)
            QueueCaretRead();
    }

    private void PreviewPointer(object sender, MouseButtonEventArgs e) => QueueCaretRead();

    // A collapsed caret can move without raising SelectionChanged. Read after TextBox has
    // handled navigation, keeping the final position for draft transfers and IME cancellation.
    private void QueueCaretRead()
    {
        if (_caretPending || IsProvisional || CaretMoved is null) return;
        _caretPending = true;
        _ = _field.Dispatcher.BeginInvoke(() =>
        {
            _caretPending = false;
            if (!_subscribed || IsProvisional || _field is not TextBox { IsKeyboardFocused: true } field) return;
            var current = GridEditText.From(field);
            if (_draft == current) return;
            _draft = current;
            CaretMoved?.Invoke(this, EventArgs.Empty);
        }, DispatcherPriority.Loaded);
    }

    private void Remember()
    {
        if (!IsProvisional && _field is TextBox textBox)
            _draft = GridEditText.From(textBox);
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
            _window.LocationChanged += WindowGeometryChanged;
            _window.SizeChanged += WindowGeometryChanged;
            _window.DpiChanged += WindowGeometryChanged;
        }
        ActivityChanged?.Invoke(this, EventArgs.Empty);
        QueuePlacement();
    }

    private void Updated(object? sender, CompositionEventArgs e)
    {
        if (ReferenceEquals(InputMethod.CurrentTarget, _field))
            QueuePlacement();
    }

    private void Ended(object? sender, CompositionResultEventArgs e)
    {
        if (_active && ReferenceEquals(InputMethod.CurrentTarget, _field))
            Finish(e);
    }

    private void Finish(CompositionResultEventArgs result)
    {
        bool accepted = !string.IsNullOrEmpty(result.Result);
        _active = false;
        _field.LayoutUpdated -= UpdatePlacement;
        if (_window is not null)
        {
            _window.LocationChanged -= WindowGeometryChanged;
            _window.SizeChanged -= WindowGeometryChanged;
            _window.DpiChanged -= WindowGeometryChanged;
            _window = null;
        }
        _placement = null;
        if (!accepted && _field is TextBox textBox)
        {
            _restoring = true;
            try
            {
                if (textBox.Text != _draft.Text) textBox.Text = _draft.Text;
                _draft.SelectIn(textBox);
            }
            finally { _restoring = false; }
        }
        Remember();
        if (accepted) Accepted?.Invoke(this, result);
        ActivityChanged?.Invoke(this, EventArgs.Empty);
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
        var current = new Placement(window, new Point(window.Left, window.Top), _field.TransformToAncestor(null),
            new Size(_field.ActualWidth, _field.ActualHeight), window.DpiScale,
            InputMethod.CompositionString, InputMethod.CompositionCursor);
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
        if (_field is TextBox textBox)
        {
            textBox.TextChanged -= TextChanged;
            textBox.SelectionChanged -= SelectionChanged;
            textBox.PreviewKeyDown -= PreviewNavigation;
            textBox.PreviewMouseDown -= PreviewPointer;
            textBox.PreviewMouseUp -= PreviewPointer;
        }
    }

    private readonly record struct Placement(Window Window, Point WindowLocation, Point Origin, Size Size, double Scale,
        string Text, int Cursor);
}
