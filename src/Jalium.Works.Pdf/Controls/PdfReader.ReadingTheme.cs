using Jalium.UI;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    internal bool IsPrintPreview { get; init; }

    /// <summary>Identifies the PDF reading theme dependency property.</summary>
    public static readonly DependencyProperty ReadingThemeProperty = DependencyProperty.Register(nameof(ReadingTheme),
        typeof(PdfReadingTheme), typeof(PdfReader),
        new PropertyMetadata(PdfReadingTheme.Original, (owner, _) => ((PdfReader)owner).ReadingThemeChanged(),
            (_, value) => value is PdfReadingTheme.Original or PdfReadingTheme.Dark or PdfReadingTheme.HighContrast
                ? value : PdfReadingTheme.Original));

    /// <summary>Gets or sets the palette used to display PDF pages during reading.</summary>
    public PdfReadingTheme ReadingTheme
    {
        get => (PdfReadingTheme)GetValue(ReadingThemeProperty)!;
        set => SetValue(ReadingThemeProperty, value);
    }

    private void ReadingThemeChanged()
    {
        _tools.RefreshReadingTheme();
        if (_restoringView || _disposed || IsPrintPreview) return;
        if (_restoredView is { } view) _restoredView = view with { ReadingTheme = ReadingTheme };
        if (_pdf is { } pdf) _ = RenderAsync(PageForView(pdf.PageCount), scaleOnly: true);
    }

    private static DecodedImage ApplyReadingTheme(DecodedImage image, PdfReadingTheme theme, CancellationToken token)
    {
        var colored = ReadingPagePalette.Recolor(image.Pixels.Span, image.Width, image.Height, image.Stride,
            image.Format == NativePixelFormat.Rgba8, (DocumentReadingTheme)theme, token);
        return new DecodedImage(colored, image.Width, image.Height, image.Width * 4, image.Format);
    }

    private sealed partial class ReaderTools
    {
        public IReadOnlyList<string> ReadingThemeChoices { get; } = ["原色", "暗色", "高对比"];
        public Visibility ReadingThemeVisibility => UiState.Visible(!_owner.IsPrintPreview);
        public bool DarkReading => !_owner.IsPrintPreview && _owner.ReadingTheme == PdfReadingTheme.Dark;

        public int ReadingThemeIndex
        {
            get => (int)_owner.ReadingTheme;
            set
            {
                if (value >= 0 && value < ReadingThemeChoices.Count) _owner.ReadingTheme = (PdfReadingTheme)value;
            }
        }

        internal void RefreshReadingTheme()
        {
            Notify(nameof(ReadingThemeIndex));
            Notify(nameof(DarkReading));
        }
    }
}
