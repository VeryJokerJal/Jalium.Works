using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.Works.Sdk.UI;

public class WorkButton : Button
{
    static WorkButton() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkButton), new FrameworkPropertyMetadata(typeof(WorkButton)));
    public static readonly DependencyProperty IconProperty =
        DependencyProperty.Register(nameof(Icon), typeof(string), typeof(WorkButton), new PropertyMetadata(""));
    public static readonly DependencyProperty DetailProperty =
        DependencyProperty.Register(nameof(Detail), typeof(string), typeof(WorkButton), new PropertyMetadata(""));
    public static readonly DependencyProperty AccentProperty =
        DependencyProperty.Register(nameof(Accent), typeof(Brush), typeof(WorkButton), new PropertyMetadata(null));
    public static readonly DependencyProperty TintProperty =
        DependencyProperty.Register(nameof(Tint), typeof(Brush), typeof(WorkButton), new PropertyMetadata(null));
    public static readonly DependencyProperty IsCurrentProperty =
        DependencyProperty.Register(nameof(IsCurrent), typeof(bool), typeof(WorkButton), new PropertyMetadata(false));
    public static readonly DependencyProperty AccessibleNameProperty =
        DependencyProperty.Register(nameof(AccessibleName), typeof(string), typeof(WorkButton),
            new PropertyMetadata("", (owner, args) => Jalium.UI.Automation.AutomationProperties.SetName(owner, (string?)args.NewValue ?? "")));

    public string Icon { get => (string)GetValue(IconProperty)!; set => SetValue(IconProperty, value); }
    public string Detail { get => (string)GetValue(DetailProperty)!; set => SetValue(DetailProperty, value); }
    public Brush? Accent { get => (Brush?)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    public Brush? Tint { get => (Brush?)GetValue(TintProperty); set => SetValue(TintProperty, value); }
    public bool IsCurrent { get => (bool)GetValue(IsCurrentProperty)!; set => SetValue(IsCurrentProperty, value); }
    public string AccessibleName { get => (string)GetValue(AccessibleNameProperty)!; set => SetValue(AccessibleNameProperty, value); }
}

internal abstract class Bindable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T storage, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(storage, value))
            return false;
        storage = value;
        Notify(name);
        return true;
    }
}

internal sealed class WorksCommand(Action<object?> execute, Predicate<object?>? enabled = null) : ICommand
{
    public WorksCommand(Action execute, Func<bool>? enabled = null)
        : this(_ => execute(), enabled is null ? null : _ => enabled()) { }

    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => enabled?.Invoke(parameter) ?? true;
    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
            execute(parameter);
    }
    public void Requery() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

internal static class UiState
{
    internal static Visibility Visible(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    internal static async Task PublishAsync(Dispatcher dispatcher, LatestUiRequest.Request request, Action apply,
        bool completeOnCancellation = false)
    {
        if (!request.IsCurrent || dispatcher.HasShutdownStarted) return;
        try
        {
            await dispatcher.InvokeAsync(() =>
            {
                if (request.IsCurrent) apply();
            }, DispatcherPriority.Normal, completeOnCancellation ? CancellationToken.None : request.Token).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested || dispatcher.HasShutdownStarted) { }
    }

    internal static SolidColorBrush Brush(string value) => new(PaintColor(value, Color.FromRgb(23, 41, 34)));

    private static Color PaintColor(string value, Color fallback)
    {
        var hex = value.AsSpan().TrimStart('#');
        return hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb)
            ? Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : fallback;
    }
}
