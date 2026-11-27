using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Pdf;

/// <summary>Template-driven language input for Word's tagged PDF export.</summary>
public class PdfTaggedExportSettings : Control
{
    static PdfTaggedExportSettings() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfTaggedExportSettings),
        new FrameworkPropertyMetadata(typeof(PdfTaggedExportSettings)));

    public static readonly DependencyProperty LanguageTagProperty = DependencyProperty.Register(nameof(LanguageTag), typeof(string),
        typeof(PdfTaggedExportSettings), new PropertyMetadata(""));

    public string LanguageTag { get => (string)GetValue(LanguageTagProperty)!; set => SetValue(LanguageTagProperty, value); }
}
