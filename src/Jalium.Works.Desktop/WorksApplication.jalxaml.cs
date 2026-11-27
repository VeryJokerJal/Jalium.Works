using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Themes;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

public partial class WorksApplication : Application
{
    private ResourceDictionary? _palette;
    private WorksAppearanceMode? _mode;

    public WorksApplication() => InitializeComponent();
    internal string[] InitialFiles { get; private set; } = [];

    protected override void OnStartup(StartupEventArgs e)
    {
        InitialFiles = e.Args.Where(File.Exists).ToArray();
        ApplyAppearance(WorksAppearanceMode.Light);
        MainWindow = new WorksWindow();
        base.OnStartup(e);
    }

    internal bool ApplyAppearance(WorksAppearanceMode preference)
    {
        var effective = SystemParameters.HighContrast ? WorksAppearanceMode.HighContrast : preference;
        if (_mode == effective && Equals(ResourceDictionary.CurrentThemeKey, effective.ToString()))
            return false;

        ThemeManager.ApplyTheme(effective == WorksAppearanceMode.Light ? ThemeVariant.Light : ThemeVariant.Dark);
        ResourceDictionary.CurrentThemeKey = effective.ToString();
        var palette = WorksAppearance.CreatePalette(effective);
        var dictionaries = Resources.MergedDictionaries;
        int index = _palette is null ? -1 : dictionaries.IndexOf(_palette);
        if (index < 0) dictionaries.Add(palette);
        else dictionaries[index] = palette;
        _palette = palette;
        _mode = effective;
        return true;
    }
}
