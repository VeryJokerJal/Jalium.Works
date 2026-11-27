using Jalium.UI;
using Jalium.UI.Controls.Themes;
using Jalium.Works.Excel;

namespace Jalium.Works.Sdk.Embedded;

public partial class SampleApplication : Application
{
    public SampleApplication() => InitializeComponent();
    protected override void OnStartup(StartupEventArgs e)
    {
        ThemeManager.ApplyTheme(ThemeVariant.Light);
        Resources.MergedDictionaries.Add(ExcelSdk.CreateTheme());
        MainWindow = new SampleWindow();
        base.OnStartup(e);
    }
}
