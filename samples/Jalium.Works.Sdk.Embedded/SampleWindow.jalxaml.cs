using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Excel;

namespace Jalium.Works.Sdk.Embedded;

public partial class SampleWindow : Window
{
    private readonly WorksSession _session = ExcelSdk.Create();

    public SampleWindow()
    {
        InitializeComponent();
        var sheet = ExcelSdk.GetDocument(_session).Sheets[0];
        var heading = new CellStyle(Bold: true, Color: "#305C72", Fill: "#DBEAEF");
        var cells = ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(new CellAddress(0, 0), new Cell("任务", CellValueKind.Text, heading))
            .Add(new CellAddress(0, 1), new Cell("完成量", CellValueKind.Text, heading))
            .Add(new CellAddress(1, 0), new Cell("录入"))
            .Add(new CellAddress(1, 1), new Cell("18"))
            .Add(new CellAddress(2, 0), new Cell("复核"))
            .Add(new CellAddress(2, 1), new Cell("24"))
            .Add(new CellAddress(3, 0), new Cell("合计", CellValueKind.Text, heading))
            .Add(new CellAddress(3, 1), new Cell("=SUM(B2:B3)", Style: heading))
            .Add(new CellAddress(4, 0), new Cell("完成目标"))
            .Add(new CellAddress(4, 1), new Cell("=DEMO.PROGRESS(B4,60)"))
            .Add(new CellAddress(4, 2), new Cell("在公式计算面板中选择“运行函数”"));
        _session.ApplyCommands(new ApplyRequest(_session.DocumentId, 0, Guid.NewGuid(), "sdk-sample", [new SetCells(sheet.Id, cells)]));
        if (Editor is { } editor)
        {
            editor.DataContext = _session;
            editor.SdkSession = _session;
            editor.SetCustomFunctions(new([
                new("DEMO.PROGRESS", [ExcelFunctionParameter.Number, ExcelFunctionParameter.Number],
                    static (args, _) => new(FormulaValue.String(args[1].Values[0].Number <= 0 ? "目标需为正数" :
                        (args[0].Values[0].Number / args[1].Values[0].Number).ToString("P0"))), IsPure: true)
            ], ["DEMO.PROGRESS"]));
        }
        Closed += async (_, _) =>
        {
            if (Editor is { } current)
            {
                current.SdkSession = null;
                current.ClearValue(FrameworkElement.DataContextProperty);
                current.Dispose();
            }
            await _session.DisposeAsync();
        };
    }

    private void Find(object sender, RoutedEventArgs args) => Editor?.Find();
    private void MoveWindow(object sender, MouseButtonEventArgs args) => DragMove();
    private void MinimizeWindow(object sender, RoutedEventArgs args) => WindowState = WindowState.Minimized;
    private void CloseWindow(object sender, RoutedEventArgs args) => Close();

    private void Undo(object sender, RoutedEventArgs args)
    {
        Editor?.CommitPendingInput();
        _session.Undo();
    }
}
