using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;

namespace Jalium.Works.Sdk.UI;

/// <summary>Displays a Works icon using the host's control template.</summary>
public sealed class WorkGlyph : Control
{
    static WorkGlyph() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkGlyph), new FrameworkPropertyMetadata(typeof(WorkGlyph)));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(WorkGlyph), new PropertyMetadata("", OnTextChanged));

    private static readonly DependencyPropertyKey GeometryPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(Geometry), typeof(Geometry), typeof(WorkGlyph), new PropertyMetadata(null));
    public static readonly DependencyProperty GeometryProperty = GeometryPropertyKey.DependencyProperty;

    private static readonly DependencyPropertyKey FallbackTextPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(FallbackText), typeof(string), typeof(WorkGlyph), new PropertyMetadata(""));
    public static readonly DependencyProperty FallbackTextProperty = FallbackTextPropertyKey.DependencyProperty;

    public string Text { get => (string)GetValue(TextProperty)!; set => SetValue(TextProperty, value); }
    public Geometry? Geometry => (Geometry?)GetValue(GeometryProperty);
    public string FallbackText => (string)GetValue(FallbackTextProperty)!;

    private static void OnTextChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var glyph = (WorkGlyph)owner;
        var text = args.NewValue as string;
        var geometry = text is { Length: 1 } ? WorksGlyphPaths.Find(text[0]) : null;
        glyph.SetValue(GeometryPropertyKey, geometry);
        glyph.SetValue(FallbackTextPropertyKey, geometry is null ? text ?? "" : "");
    }
}
